import assert from "node:assert/strict";
import test from "node:test";

// The details drawn in sections, against an engine that answers one photo, and the line each section shows closed.
const page = {};
globalThis.window = { addEventListener() {} };
globalThis.document = { activeElement: null, addEventListener() {} };
globalThis.addEventListener = (type, handler) => {
	page[type] = handler;
};
globalThis.removeEventListener = (type, handler) => {
	if (page[type] === handler) delete page[type];
};
const { createDetails } = await import("../../apps/web/src/photo/details.mjs");
const { SECTIONS } = await import("../../apps/web/src/photo/sections.mjs");
const { exportLine, sensitiveLine, wordsLine } = await import("../../apps/web/src/photo/rows-about.mjs");
const { cameraLine, lookLine } = await import("../../apps/web/src/photo/rows-look.mjs");
const { peopleLine, placeOf, whenLine } = await import("../../apps/web/src/photo/rows-place.mjs");
const { historyLine } = await import("../../apps/web/src/photo/rows-history.mjs");
const { stackLine } = await import("../../apps/web/src/photo/rows-stack.mjs");
const { takenOf } = await import("../../apps/web/src/photo/rows-taken.mjs");
const { weatherLine } = await import("../../apps/web/src/photo/rows-weather.mjs");

const json = (body) => ({ ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => body });

/** A photo with something for every section: named and unnamed people, a place and a trip, words, a look, weather, a file and a change. */
function fullDetail(id = "m1") {
	return {
		state: "active",
		listing: { minnexItemId: id },
		values: { deviceLabel: "GoPro HD2", effective: { capturedAt: { local: "2012-09-02T10:41:17", precision: "datetime", source: "camera" } } },
		faces: { people: [{ personId: "p1" }], faces: [], unnamed: [{ faceId: "f1" }] },
		place: { state: "located", source: "gps", ownPosition: true, position: { lat: 37.97, lon: 23.72 }, place: { id: "athens", name: "Athens", county: "Attica", country: "Greece" } },
		trip: { state: "on_trip", tripId: "t1", title: "Italy and Greece" },
		ai: {
			state: "read",
			contentType: { singular: "Photo" },
			keywords: [{ label: "Sailing", group: "activity", conceptId: "sailing" }],
			tags: [{ label: "Sailboat" }],
			ownKeywords: ["Boat trip"],
			textInPhoto: { state: "text", text: "NAPAPIJRI" },
			sharpness: { band: "sharp" },
			appeal: { band: "good" },
			sensitive: { assessed: true, state: "notSensitive", p: 0.002, highestReading: { label: "Partial exposure", p: 0.002 } },
		},
		similar: { nearDuplicateGroup: "g1" },
		color: { state: "analyzed", palette: [{ hex: "#1c1c24", share: 40 }], shadeLabel: "Onyx", temperature: "cool", colorfulness: 20 },
		capture: { make: "GoPro", model: "HD2", format: "jpeg", pixels: [3840, 2880], megapixels: 11.1, fileSize: 6_500_000, modes: ["live"], originKind: "social", originApp: "Instagram", exposure: { iso: 100 } },
		fileCopies: [{ fileCopyId: "fc1", fileName: "GOPR0001.JPG", isShown: true, width: 3840, height: 2880, fileSize: 6_500_000 }],
		weather: { state: "hour", location: { lat: 37.97, lon: 23.72, source: "gps" }, reading: { detail: "Clear sky", temperature: 27.4, api: "archive", hour: "10:00", sunElevation: 40, day: {} } },
		history: [{ id: "h1", at: "2026-10-02T10:00:00Z", text: "Merged with another copy of this photo", kind: "identity" }],
		historyTotal: 1,
		intent: { values: {} },
	};
}

/** A photo with as little as a photo can have: no people, no analysis, no changes. */
const bareDetail = (id) => ({ state: "active", listing: { minnexItemId: id }, values: {}, faces: { people: [], faces: [], unnamed: [] }, fileCopies: [], history: [], historyTotal: 0, intent: { values: {} } });

function installEngine(detailOf) {
	globalThis.fetch = async (url, options = {}) => {
		const path = String(url).replace("/api/app", "");
		if (path.startsWith("/events")) return new Promise(() => {});
		if (path === "/people/cards") return json({ people: JSON.parse(options.body).personIds.map((id) => ({ id, name: "Anna Berg" })) });
		const id = /^\/minnex-items\/(\w+)\?/.exec(path)?.[1];
		if (id) return json({ minnexItem: detailOf(id) });
		throw new Error(`unexpected ${path}`);
	};
}

function mount(layout) {
	const handlers = {};
	const aside = {
		innerHTML: "",
		scrollTop: 0,
		classList: { add() {}, remove() {} },
		querySelector: () => null,
		querySelectorAll: () => [],
		addEventListener: (type, handler, options) => {
			// The click a drop swallows is not the details' own.
			if (!options?.capture) handlers[type] = handler;
		},
		removeEventListener() {},
		contains: () => true,
	};
	// The sections drawn, as the moving reads them: by their ids.
	aside.querySelectorAll = (selector) => (selector === ".pv-sec"
		? sectionsOf(aside.innerHTML).map((section, i) => ({ dataset: { sec: section.id }, querySelector: () => ({ focus() {} }), classList: { remove() {} }, getBoundingClientRect: () => ({ left: 0, right: 100, top: i * 30, bottom: i * 30 + 30 }) }))
		: []);
	const orders = [];
	const details = createDetails(aside, {
		hooks: { onPerson() {}, onNameFaces() {} },
		veiled: () => false,
		close() {},
		follow() {},
		changed() {},
		detailChanged() {},
		isStackTile: () => false,
		stackCount: () => 0,
		stackLevel: () => "moments",
		layout: () => layout,
		setOrder: (order, message) => orders.push([order, message]),
	});
	const click = (act, arg) => handlers.click({ target: { closest: () => ({ dataset: { act, arg } }) }, preventDefault() {} });
	return { aside, details, click, handlers, orders };
}

const tile = { roughDate: { short: "Sep 2012" } };
const OPEN = { order: [], hidden: [], start: "open" };
const CLOSED = { order: [], hidden: [], start: "closed" };

/** The sections drawn, in order: id, whether open, the line of a closed one, the labels of an open one's rows. */
function sectionsOf(html) {
	return html.split("<section").slice(1).map((part) => ({
		id: /data-sec="(\w+)"/.exec(part)[1],
		open: !part.includes('class="pv-sec closed"'),
		line: /<span class="pv-line">([^<]*)<\/span>/.exec(part)?.[1] ?? null,
		labels: [...part.matchAll(/<dt>([^<]*)<\/dt>/g)].map((match) => match[1]),
		solo: part.includes('<dl class="solo">'),
		rows: part.includes("<dl"),
	}));
}

test("every row of the details is in its section, the sections in their order", async () => {
	installEngine(() => fullDetail());
	const { aside, details } = mount(OPEN);
	await details.show("m1", tile);
	const sections = sectionsOf(aside.innerHTML);
	assert.deepEqual(sections.map((section) => section.id), ["people", "when", "words", "look", "weather", "camera", "sensitive", "export", "history"], "a photo that is no stack has no Stack section");
	const labels = Object.fromEntries(sections.map((section) => [section.id, section.labels]));
	assert.deepEqual(labels.when, ["Taken", "Place", "Trip"]);
	assert.deepEqual(labels.words, ["Title", "Caption", "Keywords", "Text", "Kind"]);
	assert.deepEqual(labels.look, ["Quality", "Colors", "Tone"]);
	assert.deepEqual(labels.weather.slice(0, 1), ["Weather"]);
	assert.deepEqual(labels.camera, ["Camera", "Exposure", "Capture", "Format", "Origin", "Source", "File"]);
	// A section of one row shows it without its label.
	for (const id of ["people", "sensitive", "export", "history"]) assert.ok(sections.find((section) => section.id === id).solo, `${id} shows its one row without a label`);
	assert.ok(!sections.find((section) => section.id === "when").solo);
	assert.match(aside.innerHTML, /Anna Berg/);
	assert.ok(sections.every((section) => section.open && section.line === null), "open sections show their rows, not their line");
});

test("closed, each section is its heading and one line, and none of its rows", async () => {
	installEngine(() => fullDetail());
	const { aside, details } = mount(CLOSED);
	await details.show("m1", tile);
	const sections = sectionsOf(aside.innerHTML);
	assert.ok(sections.every((section) => !section.open && !section.rows), "no rows are drawn");
	assert.deepEqual(Object.fromEntries(sections.map((section) => [section.id, section.line])), {
		people: "Anna Berg · 1 unnamed",
		when: "10:41 · Athens · Italy and Greece",
		words: "Boat trip · Sailing · Sailboat",
		look: "sharp · good · has look-alikes · Onyx",
		weather: "Clear sky · 27 °C",
		camera: "GoPro HD2 · JPEG · Live Photo · saved from Instagram",
		sensitive: "Not sensitive",
		export: "Included",
		history: "1 change",
	});
	assert.doesNotMatch(aside.innerHTML, /Merged with another copy/, "a closed History draws none of its lines");
});

test("the layout's order and hidden sections decide which sections show, and in what order", async () => {
	installEngine(() => fullDetail());
	const { aside, details } = mount({ order: ["history", "weather", "people"], hidden: ["look", "camera", "history"], start: "closed" });
	await details.show("m1", tile);
	assert.deepEqual(sectionsOf(aside.innerHTML).map((section) => section.id), ["weather", "people", "when", "words", "sensitive", "export"]);
});

test("a photo without people, analysis or changes leaves those sections out", async () => {
	installEngine((id) => bareDetail(id));
	const { aside, details } = mount(OPEN);
	await details.show("m2", tile);
	assert.deepEqual(sectionsOf(aside.innerHTML).map((section) => section.id), ["when", "words", "weather", "camera", "export"]);
});

test("a section opened stays open through a refresh, and the next photo starts as the layout says", async () => {
	installEngine((id) => fullDetail(id));
	const { aside, details, click } = mount(CLOSED);
	await details.show("m1", tile);
	click("section", "weather");
	const open = () => sectionsOf(aside.innerHTML).filter((section) => section.open).map((section) => section.id);
	assert.deepEqual(open(), ["weather"]);
	await details.refresh();
	assert.deepEqual(open(), ["weather"], "a change read again keeps what the user opened");
	click("section", "weather");
	assert.deepEqual(open(), []);
	click("section", "history");
	await details.show("m2", tile);
	assert.deepEqual(open(), [], "another photo starts with every section closed");
});

test("a section stays open while its form is, and closing it closes the form", async () => {
	installEngine(() => fullDetail());
	const { aside, details, click } = mount(CLOSED);
	await details.show("m1", tile);
	click("edit", "title");
	const words = () => sectionsOf(aside.innerHTML).find((section) => section.id === "words");
	assert.ok(words().open, "the title's form opens its section");
	assert.match(aside.innerHTML, /data-form="title"/);
	assert.ok(details.hasForm());
	click("section", "words");
	assert.ok(!words().open);
	assert.equal(details.hasForm(), false, "the form went with its section");
	click("edit", "kw");
	assert.ok(words().open, "another form opens its section again");
});

test("an arrow key moves a section among the ones shown, and the hidden and empty ones keep their places", async () => {
	installEngine(() => fullDetail());
	const layout = { order: [], hidden: ["look"], start: "closed" };
	const { aside, details, handlers, orders } = mount(layout);
	await details.show("m1", tile);
	const section = { dataset: { sec: "weather" } };
	const grip = { closest: (selector) => (selector === "[data-sgrip]" ? grip : selector === ".pv-sec" ? section : null) };
	handlers.keydown({ key: "ArrowUp", target: grip, preventDefault() {}, stopPropagation() {} });
	assert.deepEqual(orders, [[["people", "when", "stack", "weather", "words", "look", "camera", "apple", "sensitive", "export", "history"], "Weather moved up"]]);
	layout.order = orders[0][0];
	details.render();
	assert.deepEqual(sectionsOf(aside.innerHTML).map((shown) => shown.id), ["people", "when", "weather", "words", "camera", "sensitive", "export", "history"]);
});

test("a section moved down on a photo without a stack passes the next one shown and stays before Stack", async () => {
	installEngine(() => fullDetail());
	const { details, handlers, orders } = mount({ order: [], hidden: [], start: "closed" });
	await details.show("m1", tile);
	const section = { dataset: { sec: "people" } };
	const grip = { closest: (selector) => (selector === "[data-sgrip]" ? grip : selector === ".pv-sec" ? section : null) };
	handlers.keydown({ key: "ArrowDown", target: grip, preventDefault() {}, stopPropagation() {} });
	assert.deepEqual(orders, [[["when", "people", "stack", "words", "look", "weather", "camera", "apple", "sensitive", "export", "history"], "People moved down"]]);
});

test("while a section is dragged the details are not drawn again; the drop draws what changed meanwhile", async () => {
	installEngine(() => fullDetail());
	const { aside, details, handlers } = mount(CLOSED);
	await details.show("m1", tile);
	const section = { dataset: { sec: "weather" }, classList: { add() {}, remove() {} }, style: {}, getBoundingClientRect: () => ({ left: 0, right: 100, top: 0, bottom: 30 }) };
	const grip = { setPointerCapture() {}, closest: (selector) => (selector === "[data-sgrip]" ? grip : selector === ".pv-sec" ? section : null) };
	handlers.pointerdown({ button: 0, pointerType: "mouse", pointerId: 1, clientX: 0, clientY: 10, target: grip, preventDefault() {} });
	const before = aside.innerHTML;
	aside.innerHTML = "lifted";
	await details.refresh();
	assert.equal(aside.innerHTML, "lifted", "a refresh does not take the lifted section away");
	page.pointerup({});
	assert.equal(aside.innerHTML, before, "the drop draws the details again");
});

test("the line of each section, from what the photo has", () => {
	const detail = fullDetail();
	const taken = takenOf(detail, tile);
	assert.equal(peopleLine([{ name: "Anna Berg" }, { name: "Bo Dahl" }], 0), "Anna Berg, Bo Dahl");
	assert.equal(peopleLine([], 3), "3 unnamed");
	assert.equal(whenLine(taken, placeOf({}), null, null), "10:41 · no place yet");
	assert.equal(whenLine(takenOf({ values: { effective: { capturedAt: { local: "2012-09-02", precision: "date", source: "camera" } } } }, tile), placeOf(detail), null, { state: "linked", sport: "sailing" }), "only the date · Athens · Sailing");
	assert.equal(whenLine(takenOf({ values: {} }, {}), placeOf({}), null, null), "no date · no place yet");
	assert.equal(stackLine({ state: "stacked", isCover: true, level: "scenes" }, 373), "On top of 373 photos of one scene");
	assert.equal(stackLine({ state: "stacked", isCover: false, level: "moments" }, 2), "One of 2 photos taken in the same moment");
	assert.equal(stackLine({ state: "stacked", isCover: true, level: "bursts", userChoice: "m1", coverMinnexItemId: "m1" }, 6), "On top of 6 photos in a burst, chosen by you");
	assert.equal(wordsLine({ ai: { keywords: [], tags: [] }, intent: { values: { caption: { value: { text: "Lunch on deck" } } } } }), "Lunch on deck");
	assert.equal(wordsLine({ ai: { textInPhoto: { state: "text", text: "  MAHA \n NAPAPIJRI " } } }), "MAHA NAPAPIJRI");
	assert.equal(wordsLine({}), "No keywords yet");
	assert.equal(lookLine({ ai: { state: "read", sharpness: { band: "soft" } } }), "a little soft");
	assert.equal(weatherLine({ state: "no_data" }, taken, { hasLocation: false }), "No location to look up");
	assert.equal(weatherLine({ state: "off" }, taken, { hasLocation: true }), "Weather lookups are off", "the line has no link in it");
	assert.equal(weatherLine({ state: "day", reading: { day: { detail: "Rain", low: 9.2, high: 14.4 } } }, { known: true, rough: false }, { hasLocation: true }), "Rain · 9° to 14°");
	assert.equal(cameraLine({ values: { counts: { files: 2 } }, capture: { make: "Apple", model: "iPhone 14 Pro Max", format: "heic", modes: ["hdr", "live"], originKind: "none" }, fileCopies: [{}] }), "iPhone 14 Pro Max · HEIC · Live Photo · 2 files");
	assert.equal(cameraLine({ values: { deviceLabel: "none" } }), "No camera data");
	assert.doesNotMatch(cameraLine({ capture: { make: "Canon", model: "Canon EOS 5D", format: "jpeg", originKind: "edited", originApp: "Lightroom" } }), /edited/i, "the camera line names no editor");
	assert.equal(sensitiveLine({ ai: { sensitive: { assessed: true, state: "blurred", decidedBy: "you" } } }), "Blurred · your choice");
	assert.equal(sensitiveLine({ ai: { sensitive: { assessed: false } } }), "");
	assert.equal(exportLine({ intent: { values: { export: { value: {} } } } }), "Excluded");
	assert.equal(exportLine({ intent: { values: {} } }), "Included");
	assert.equal(historyLine(1), "1 change");
	assert.equal(historyLine(1200), "1,200 changes");
	assert.deepEqual(SECTIONS.map((section) => section.label), ["People", "When and where", "Stack", "Words", "Look", "Weather", "Camera and file", "Apple Photos", "Sensitive", "Excluded", "History"]);
});
