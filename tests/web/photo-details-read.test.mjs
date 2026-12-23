import assert from "node:assert/strict";
import test from "node:test";

// The details column reads the engine through fetch: a stand-in for it answers each route and counts the requests.
globalThis.window = { addEventListener() {} };
globalThis.document = { activeElement: null, addEventListener() {} };
const { createDetails } = await import("../../apps/web/src/photo/details.mjs");

const json = (body) => ({ ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => body });

function entries(from, count) {
	return Array.from({ length: count }, (_, at) => ({ id: `h${from + at}`, at: "2026-09-01T10:00:00Z", text: `Change ${from + at}`, kind: "intent", canPutBack: false }));
}

/** An engine for one photo: its detail, its stack (held until `releaseStack`), the people cards and the history pages. */
function installEngine({ history = 10, historyTotal: initialTotal = 10, values = {}, place = undefined } = {}) {
	let historyTotal = initialTotal;
	const requests = [];
	let releaseStack = () => {};
	const stackHeld = new Promise((resolve) => (releaseStack = resolve));
	globalThis.fetch = async (url, options = {}) => {
		const path = String(url).replace("/api/app", "");
		const method = options.method ?? "GET";
		// The events long poll that starts with the first card never answers: nothing happens in these photos.
		if (path.startsWith("/events")) return new Promise(() => {});
		requests.push(`${method} ${path}`);
		if (method === "POST" && path === "/people/cards") {
			const ids = JSON.parse(options.body).personIds;
			return json({ people: ids.map((id) => ({ id, name: { p1: "Anna Berg", p2: "Bo Dahl" }[id] ?? id })) });
		}
		if (/^\/minnex-items\/m[12]\/stack/.test(path)) {
			await stackHeld;
			return json({ state: "stacked", level: "moments", stackId: "moment:1", coverMinnexItemId: "m2", coverBy: "look", memberCount: 2, isCover: false, members: [{ minnexItemId: "m1" }, { minnexItemId: "m2" }] });
		}
		if (path.startsWith("/minnex-items/m1/history")) {
			const offset = Number(new URL(path, "http://x").searchParams.get("offset"));
			return json({ total: historyTotal, offset, entries: entries(offset, Math.min(50, historyTotal - offset)) });
		}
		const own = /^\/minnex-items\/(m\d)\?/.exec(path)?.[1];
		if (own || path.startsWith("/minnex-items/m1")) {
			return json({
				minnexItem: {
					state: "active",
					listing: { minnexItemId: own ?? "m1" },
					faces: { people: [{ personId: "p1" }, { personId: "p2" }], faces: [], unnamed: [] },
					history: entries(0, history),
					historyTotal,
					fileCopies: [],
					values,
					...(place ? { place } : {}),
				},
			});
		}
		throw new Error(`unexpected ${method} ${path}`);
	};
	return { requests, releaseStack, setHistoryTotal: (total) => (historyTotal = total) };
}

/** The details with every section open, as Settings can start them. */
function mount({ stacked = false, level = "moments" } = {}) {
	const handlers = {};
	const aside = {
		innerHTML: "",
		scrollTop: 0,
		querySelector: () => null,
		querySelectorAll: () => [],
		addEventListener: (type, handler) => (handlers[type] = handler),
		contains: () => true,
	};
	const caption = { innerHTML: "", addEventListener() {}, contains: () => false };
	const changes = [];
	const details = createDetails(aside, {
		caption,
		hooks: {},
		veiled: () => false,
		close() {},
		follow() {},
		changed() {},
		detailChanged: (detail) => changes.push(detail.stack?.state ?? "no stack"),
		isStackTile: () => (typeof stacked === "function" ? stacked() : stacked),
		stackCount: () => 2,
		stackLevel: () => level,
		layout: () => ({ order: [], hidden: [], start: "open" }),
	});
	const click = (act) => handlers.click({ target: { closest: () => ({ dataset: { act } }) }, preventDefault() {} });
	return { aside, caption, details, changes, click };
}

const settled = () => new Promise((resolve) => setTimeout(resolve, 20));
const tile = { roughDate: { short: "Sep 2026" } };

test("opening a photo with people names them from one cards request and reads no person", async () => {
	const { requests } = installEngine();
	const { aside, details } = mount();
	await details.show("m1", tile);
	assert.deepEqual(requests.filter((request) => request.includes("/people")), ["POST /people/cards"]);
	assert.match(aside.innerHTML, /Anna Berg/);
	assert.match(aside.innerHTML, /Bo Dahl/);
});

test("the details are drawn before the stack above bursts arrives, and the stack row follows it", async () => {
	const { requests, releaseStack } = installEngine();
	const { aside, details, changes } = mount({ stacked: true });
	await details.show("m1", tile);
	assert.ok(aside.innerHTML.includes("Anna Berg"), "the column is drawn while the stack is still being read");
	assert.doesNotMatch(aside.innerHTML, /One of 2 photos/);
	assert.deepEqual(changes, ["no stack"]);
	const detailRequest = requests.find((request) => request.startsWith("GET /minnex-items/m1?"));
	assert.ok(!decodeURIComponent(detailRequest).includes("stack"), "the detail does not ask for the burst view that the level's stack replaces");
	releaseStack();
	await settled();
	assert.match(aside.innerHTML, /One of 2 photos taken in the same moment/);
	assert.deepEqual(changes, ["no stack", "stacked"]);
});

test("a photo that is no stack tile asks for no stack at all", async () => {
	const { requests } = installEngine();
	const { details } = mount({ stacked: false });
	await details.show("m1", tile);
	assert.ok(!requests.some((request) => request.includes("/stack")));
	assert.ok(!decodeURIComponent(requests.find((request) => request.startsWith("GET /minnex-items/m1?"))).includes("stack"));
});

test("at the burst step the stack is the detail's own part", async () => {
	const { requests } = installEngine();
	const { details } = mount({ stacked: true, level: "bursts" });
	await details.show("m1", tile);
	assert.ok(!requests.some((request) => request.includes("/stack")));
	assert.ok(decodeURIComponent(requests.find((request) => request.startsWith("GET /minnex-items/m1?"))).includes("stack"));
});

test("a refresh with all the history open reads no history page again", async () => {
	const { requests } = installEngine({ history: 50, historyTotal: 120 });
	const { aside, details, click } = mount();
	await details.show("m1", tile);
	click("morehistory");
	await settled();
	const pages = () => requests.filter((request) => request.includes("/history")).length;
	assert.equal(pages(), 2, "the two older pages are read once, from offset 50 and 100");
	assert.match(aside.innerHTML, /Change 119/);
	await details.refresh();
	assert.equal(pages(), 2, "a refresh keeps the older lines and reads nothing more");
	assert.match(aside.innerHTML, /Change 119/);
});

test("the words for where the time came from use the rule the values name, with no provenance read", async () => {
	const effective = { capturedAt: { local: "2007-08-14T10:30:00", precision: "datetime", source: "folder" } };
	const { requests } = installEngine({ values: { effective, capturedAtRule: "folder:2007/08+filename_time" } });
	const { aside, details } = mount();
	await details.show("m1", tile);
	assert.match(aside.innerHTML, /From the folder and file names/);
	assert.ok(!decodeURIComponent(requests.find((request) => request.startsWith("GET /minnex-items/m1?"))).includes("provenance"), "the detail no longer carries every field of every file's provenance");
	installEngine({ values: { effective } });
	const plain = mount();
	await plain.details.show("m1", tile);
	assert.match(plain.aside.innerHTML, /From the folder name/);
});

test("stepping to another frame of the same stack keeps the stack until the new one answers", async () => {
	const { releaseStack } = installEngine();
	const { aside, details, changes } = mount({ stacked: true });
	await details.show("m1", tile);
	releaseStack();
	await settled();
	assert.deepEqual(changes, ["no stack", "stacked"]);
	await details.show("m2", tile);
	assert.ok(changes.length > 2 && changes.slice(2).every((report) => report === "stacked"), "the strip is never told that the photo has no stack");
	assert.match(aside.innerHTML, /One of 2 photos taken in the same moment/);
	await settled();
	assert.ok(changes.slice(2).every((report) => report === "stacked"));
});

test("stepping to a photo outside the stack draws no stack before its own answer", async () => {
	const { releaseStack } = installEngine();
	const { details, changes } = mount({ stacked: true });
	await details.show("m1", tile);
	releaseStack();
	await settled();
	await details.show("m3", tile);
	assert.equal(changes.at(-1), "no stack");
});

test("a refresh after a change was put back reads the older history lines again", async () => {
	const { requests, setHistoryTotal } = installEngine({ history: 50, historyTotal: 120 });
	const { details, click } = mount();
	await details.show("m1", tile);
	click("morehistory");
	await settled();
	const pages = () => requests.filter((request) => request.includes("/history")).length;
	assert.equal(pages(), 2);
	setHistoryTotal(121);
	await details.refresh();
	await settled();
	assert.equal(pages(), 4, "the older lines were not kept, because one of them may have been put back");
});

const detailReads = (requests) => requests.filter((request) => /^GET \/minnex-items\/m1\?/.test(request)).length;
const stackReads = (requests) => requests.filter((request) => request.includes("/stack")).length;

test("the photo shown, opened again from a stack tile above bursts, reads its stack and not its detail again", async () => {
	const { requests, releaseStack } = installEngine();
	releaseStack();
	let stacked = false;
	const { aside, details, changes } = mount({ stacked: () => stacked });
	await details.show("m1", tile);
	assert.equal(stackReads(requests), 0);
	stacked = true;
	await details.restack();
	await settled();
	assert.equal(detailReads(requests), 1);
	assert.equal(stackReads(requests), 1);
	assert.match(aside.innerHTML, /One of 2 photos taken in the same moment/);
	assert.equal(changes.at(-1), "stacked");
});

test("a stack tile taken while the detail is still on its way shows the stack once the detail is there", async () => {
	const { requests, releaseStack } = installEngine();
	releaseStack();
	let stacked = false;
	const { aside, details } = mount({ stacked: () => stacked });
	const shown = details.show("m1", tile);
	stacked = true;
	details.restack();
	await shown;
	await settled();
	assert.equal(detailReads(requests), 1);
	assert.equal(stackReads(requests), 1);
	assert.match(aside.innerHTML, /One of 2 photos taken in the same moment/);
});

test("at the burst step a photo that becomes a stack tile reads its detail again, with the stack", async () => {
	const { requests } = installEngine();
	let stacked = false;
	const { details } = mount({ stacked: () => stacked, level: "bursts" });
	await details.show("m1", tile);
	stacked = true;
	await details.restack();
	assert.equal(detailReads(requests), 2);
	assert.ok(decodeURIComponent(requests.filter((request) => request.startsWith("GET /minnex-items/m1?")).at(-1)).includes("stack"));
	// The same tile again reads nothing.
	await details.restack();
	assert.equal(detailReads(requests), 2);
});

test("a stack still on its way is not shown once the photo is shown on its own tile", async () => {
	const { requests, releaseStack } = installEngine();
	let stacked = true;
	const { aside, details, changes } = mount({ stacked: () => stacked });
	await details.show("m1", tile);
	assert.equal(stackReads(requests), 1);
	stacked = false;
	await details.restack();
	releaseStack();
	await settled();
	assert.equal(detailReads(requests), 1);
	assert.doesNotMatch(aside.innerHTML, /One of 2 photos taken in the same moment/);
	assert.notEqual(changes.at(-1), "stacked");
});

test("a photo whose details were read ahead shows them, with its caption, in the same call as it shows, and reads them once", async () => {
	const { requests } = installEngine();
	const { aside, caption, details, changes } = mount();
	const read = details.ahead("m1", { stacked: false });
	assert.equal(await read.done, true);
	details.show("m1", tile, read);
	assert.match(caption.innerHTML, /Anna Berg/, "the caption never shows empty before the details");
	assert.match(aside.innerHTML, /Anna Berg/);
	assert.deepEqual(changes, ["no stack"], "the photo view is told at once, so it lays the photo out with its caption");
	await settled();
	assert.equal(detailReads(requests), 1);
});

test("a read ahead that has not answered when the photo shows is waited for, not asked again", async () => {
	const { requests } = installEngine();
	const { aside, details } = mount();
	const read = details.ahead("m1", { stacked: false });
	const shown = details.show("m1", tile, read);
	assert.match(aside.innerHTML, /Loading details/);
	await shown;
	assert.match(aside.innerHTML, /Anna Berg/);
	assert.equal(detailReads(requests), 1);
});

const readsOf = (requests, id) => requests.filter((request) => request.startsWith(`GET /minnex-items/${id}?`)).length;

test("the details of the photos around are read ahead; stepping to one shows them at once, and stepping back shows the photo left with its own", async () => {
	const { requests } = installEngine();
	const { caption, details } = mount();
	await details.show("m1", tile);
	details.readAhead("m2", { stacked: false });
	details.readAhead("m3", { stacked: false });
	await settled();
	assert.equal(readsOf(requests, "m2"), 1);
	const next = details.ahead("m2", { stacked: false });
	assert.equal(await next.done, true, "the read ahead is the one the step takes");
	details.show("m2", tile, next);
	assert.match(caption.innerHTML, /Anna Berg/, "the caption shows with the photo");
	// Back to the photo left: its details are still there, and nothing is read again.
	const back = details.ahead("m1", { stacked: false });
	assert.equal(back.answer !== null, true);
	details.show("m1", tile, back);
	assert.match(caption.innerHTML, /Anna Berg/);
	await settled();
	assert.deepEqual([readsOf(requests, "m1"), readsOf(requests, "m2"), readsOf(requests, "m3")], [1, 1, 1], "each photo is read once");
});

test("the reads ahead of photos no longer around stop, and the photo read again when it comes back", async () => {
	const { requests } = installEngine();
	const { details } = mount();
	await details.show("m1", tile);
	details.readAhead("m2", { stacked: false });
	details.readAhead("m3", { stacked: false });
	details.readAhead("m2", { stacked: false });
	assert.equal(readsOf(requests, "m2"), 1, "a photo read ahead already is not read again");
	details.keepAhead(["m2"]);
	await settled();
	const again = details.ahead("m3", { stacked: false });
	await again.done;
	assert.equal(readsOf(requests, "m3"), 2, "the read of m3 stopped when it was no longer around");
	assert.equal(readsOf(requests, "m2"), 1);
});

test("a photo read ahead that the engine told of a change to shows with what was read, then is read again in place", async () => {
	const { requests } = installEngine();
	const { aside, details } = mount();
	await details.show("m1", tile);
	details.readAhead("m2", { stacked: false });
	details.readAhead("m3", { stacked: false });
	await settled();
	// A change to m2, and one to a person who is in no photo read ahead.
	details.outdated({ ids: ["m2"], personIds: [] });
	details.outdated({ ids: [], personIds: ["p9"] });
	await details.show("m2", tile, details.ahead("m2", { stacked: false }));
	assert.match(aside.innerHTML, /Anna Berg/, "the photo shows at once with its details");
	await settled();
	assert.equal(readsOf(requests, "m2"), 2, "then they are read again");
	// A change to a person in the photo makes it read again too.
	details.outdated({ ids: [], personIds: ["p2"] });
	await details.show("m3", tile, details.ahead("m3", { stacked: false }));
	await settled();
	assert.equal(readsOf(requests, "m3"), 2);
	// A change that names nothing may concern any photo.
	details.outdated(null);
	await details.show("m2", tile, details.ahead("m2", { stacked: false }));
	await settled();
	assert.equal(readsOf(requests, "m2"), 3);
});

test("a read ahead of another photo, or of the photo on another tile, is not taken: the photo shown reads its own", async () => {
	const { requests } = installEngine();
	const { aside, details, changes } = mount({ stacked: false });
	const other = details.ahead("m2", { stacked: false });
	await other.done;
	await details.show("m1", tile, other);
	assert.equal(detailReads(requests), 1, "the photo shown read its own details");
	const onStack = details.ahead("m1", { stacked: true });
	await details.show("m1", tile, onStack);
	assert.equal(detailReads(requests), 3, "a read for the photo as a stack tile is not the read of the photo on its own");
	assert.ok(!decodeURIComponent(requests.filter((request) => request.startsWith("GET /minnex-items/m1?")).at(-1)).includes("stack"));
	assert.ok(changes.every((report) => report === "no stack"));
	assert.match(aside.innerHTML, /Anna Berg/);
});

test("the details header subtitle and caption show saved homes prominently and street addresses over generic rural names", async () => {
	installEngine({
		values: { effective: { capturedAt: { local: "2024-06-15T14:20:00", precision: "datetime", source: "camera" } } },
		place: {
			state: "placed",
			ownPosition: true,
			position: { lat: 62.2, lon: 6.1 },
			placeHow: "gard",
			address: "Fjellveien 5, 6150 Nordfjord, Norway",
			place: { id: "no:m:1", name: "Østbygd, Nordfjord", local: "Østbygd", town: "Nordfjord", country: "Norway" },
			atPlaces: [{ kind: "home", id: "h1", label: "At Anna’s place", period: "since 2019" }],
		},
	});
	const homeView = mount();
	await homeView.details.show("m1", tile);
	assert.match(homeView.aside.innerHTML, /<div class="sub">14:20 · At Anna’s place, Nordfjord<\/div>/);
	assert.match(homeView.caption.innerHTML, /At Anna’s place, Nordfjord/);

	installEngine({
		values: { effective: { capturedAt: { local: "2024-06-15T14:20:00", precision: "datetime", source: "camera" } } },
		place: {
			state: "placed",
			ownPosition: true,
			position: { lat: 62.2, lon: 6.1 },
			placeHow: "gard",
			address: "Fjellveien 5, 6150 Nordfjord, Norway",
			place: { id: "no:m:1", name: "Østbygd, Nordfjord", local: "Østbygd", town: "Nordfjord", country: "Norway" },
		},
	});
	const streetView = mount();
	await streetView.details.show("m1", tile);
	assert.match(streetView.aside.innerHTML, /<div class="sub">14:20 · Fjellveien 5, Nordfjord<\/div>/);
	assert.match(streetView.caption.innerHTML, /Fjellveien 5, Nordfjord/);
});
