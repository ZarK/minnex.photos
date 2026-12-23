import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";
import { cleanHomeAddress, initialPlaceLabel, shortStreet } from "../../apps/web/src/people/places-model.mjs";
import { shortStreetAddress } from "../../apps/web/src/photo/rows-place.mjs";

const body = installDocument();
document.head ??= document.createElement("head");

const settle = async () => {
	for (let n = 0; n < 20; n++) await new Promise((resolve) => setImmediate(resolve));
};

const json = (data) => ({ ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => data });

let reverseHandler = async () => ({ results: [{ text: "Fjellveien 5", postcode: "6150", postTown: "Nordfjord", metres: 8, lat: 62.2, lon: 6.1 }], source: "Kartverket" });
let reverseCalls = 0;
let postedIntents = [];

globalThis.fetch = async (url, init = {}) => {
	const path = String(url).replace("/api/app", "").split("?")[0];
	if (path === "/events") return new Promise(() => {});
	if (path === "/maps/archives") return json({ archives: [] });
	if (path === "/geodata/reverse") {
		reverseCalls += 1;
		return json(await reverseHandler(url));
	}
	if (path === "/geodata/name") return json({ place: null });
	if (path === "/people") return json({ people: [{ id: "p1", name: "Anna Berg", shortName: "Anna" }] });
	if (path === "/places/workplaces") return json({ workplaces: [] });
	if (path.startsWith("/intent/")) {
		postedIntents.push({ path, body: init?.body ? JSON.parse(init.body) : null });
		return json({ changeSetId: "c-intent" });
	}
	if (path === "/packs" || path.startsWith("/packs/")) return json({ packs: [] });
	return json({});
};

const { mountPlacePicker } = await import("../../apps/web/src/people/place-picker.mjs");
const { openPlaceSheet } = await import("../../apps/web/src/people/place-sheet.mjs");
const { openPhotoPlace } = await import("../../apps/web/src/people/photo-place.mjs");
const { createActions } = await import("../../apps/web/src/photo/details-actions.mjs");
const { engine } = await import("../../apps/web/src/engine/index.mjs");

test("cleanHomeAddress, shortStreet and initialPlaceLabel format per-mode defaults cleanly", () => {
	assert.equal(cleanHomeAddress("Fjellveien 5, 6150 Nordfjord, Norway", "Norway"), "Fjellveien 5, 6150 Nordfjord");
	assert.equal(cleanHomeAddress("Fjellveien 5", "Norway"), "Fjellveien 5");
	assert.equal(shortStreet("Fjellveien 5, 6150 Nordfjord, Norway", "Nordfjord"), "Fjellveien 5");
	assert.equal(shortStreet("6150 Nordfjord, Norway", "Nordfjord"), "");
	assert.equal(shortStreet("6150 Nordfjord Sentrum", "Nordfjord"), "", "postcode + town phrase agrees with shortStreetAddress");
	assert.equal(shortStreetAddress("6150 Nordfjord Sentrum", "Nordfjord"), "");

	const fromPhoto = {
		fromPhoto: true,
		address: "Fjellveien 5, 6150 Nordfjord, Norway",
		country: "Norway",
		town: "Nordfjord",
		local: "Østbygd",
		placeName: "Østbygd, Nordfjord",
		featureName: "",
	};
	assert.equal(initialPlaceLabel(fromPhoto, "home"), "Fjellveien 5, 6150 Nordfjord");
	assert.equal(initialPlaceLabel(fromPhoto, "work"), "Fjellveien 5, 6150 Nordfjord");
	assert.equal(initialPlaceLabel(fromPhoto, "venue"), "Fjellveien 5");
	assert.equal(initialPlaceLabel(fromPhoto, "area"), "Fjellveien 5");

	// Outdoor spot prefers featureName in venue/area mode and never emits "Local, Town".
	const spot = { fromPhoto: true, address: "", featureName: "Soltoppen", local: "Østbygd", town: "Nordfjord", placeName: "Østbygd, Nordfjord" };
	assert.equal(initialPlaceLabel(spot, "home"), "");
	assert.equal(initialPlaceLabel(spot, "venue"), "Soltoppen");
	assert.equal(initialPlaceLabel({ fromPhoto: true, placeName: "Østbygd, Nordfjord", local: "Østbygd", town: "Nordfjord" }, "venue"), "Østbygd");
	assert.equal(initialPlaceLabel({ fromPhoto: true, placeName: "Near 62.2, 6.1" }, "venue"), "");
});

test("mountPlacePicker always resolves initial reverse lookup for a pin without overwriting an explicit label", async () => {
	reverseCalls = 0;
	reverseHandler = async () => ({ results: [{ text: "Fjellveien 5", postcode: "6150", postTown: "Nordfjord", metres: 6, lat: 62.2, lon: 6.1 }], source: "Kartverket" });

	const host = document.createElement("div");
	body.replaceChildren(host);
	const picker = mountPlacePicker(host, {
		engine,
		pin: [62.2, 6.1],
		label: "Soltoppen",
	});
	await settle();

	assert.equal(reverseCalls, 1, "reverse address lookup runs even with an explicit label and no map archives");
	assert.match(host.querySelector("[data-found]").textContent, /Fjellveien 5, 6150 Nordfjord/);
	assert.doesNotMatch(host.querySelector("[data-found]").textContent, /Looking up the address/);
	assert.equal(picker.state.label, "Soltoppen", "explicit label is preserved");
	assert.equal(host.querySelector("[data-label]").value, "Soltoppen");
	picker.destroy();

	// With an empty label, reverse lookup auto-fills the name field.
	const emptyHost = document.createElement("div");
	body.replaceChildren(emptyHost);
	const autoPicker = mountPlacePicker(emptyHost, { engine, pin: [62.2, 6.1], label: "" });
	await settle();
	assert.equal(autoPicker.state.label, "Fjellveien 5, 6150 Nordfjord");
	assert.equal(autoPicker.state.autoLabel, true);
	autoPicker.destroy();

	// If reverse lookup returns empty, the dialog resolves cleanly instead of hanging.
	reverseHandler = async () => ({ results: [], source: null });
	const noneHost = document.createElement("div");
	body.replaceChildren(noneHost);
	const emptyResultPicker = mountPlacePicker(noneHost, { engine, pin: [62.2, 6.1], label: "Soltoppen" });
	await settle();
	assert.match(noneHost.querySelector("[data-found]").textContent, /There is no address here/);
	emptyResultPicker.destroy();

	// If reverse lookup fails (throws), the dialog reports a lookup error instead of empty or hanging.
	reverseHandler = async () => { throw new Error("reverse lookup unavailable"); };
	const errorHost = document.createElement("div");
	body.replaceChildren(errorHost);
	const failedPicker = mountPlacePicker(errorHost, { engine, pin: [62.2, 6.1], label: "Soltoppen" });
	await settle();
	assert.match(errorHost.querySelector("[data-found]").textContent, /Could not look up the address here/);
	assert.doesNotMatch(errorHost.querySelector("[data-found]").textContent, /There is no address here|Looking up the address/);
	assert.equal(failedPicker.state.label, "Soltoppen", "explicit label is kept when reverse lookup fails");
	failedPicker.destroy();
});

test("openPlaceSheet pre-fills per mode, keeps user edits across mode switches, and passes address on venue save", async () => {
	reverseHandler = async () => ({ results: [{ text: "Fjellveien 5", postcode: "6150", postTown: "Nordfjord", metres: 6, lat: 62.2, lon: 6.1 }], source: "Kartverket" });
	const venuesAdded = [];
	const env = {
		people: {
			workplaces: async () => ({ workplaces: [] }),
			personCore: async () => ({ links: [] }),
			addVenue: async (payload, origin) => {
				venuesAdded.push({ payload, origin });
				return { changeSetId: "c1" };
			},
		},
		index: { all: () => [], get: () => null },
		pictures: { avatar: () => "" },
		context: { engine },
		say() {},
	};
	body.replaceChildren();
	openPlaceSheet({
		env,
		place: {
			fromPhoto: true,
			hint: "home",
			latitude: 62.2,
			longitude: 6.1,
			radiusM: 80,
			name: "Fjellveien 5, 6150 Nordfjord, Norway",
			address: "Fjellveien 5, 6150 Nordfjord, Norway",
			featureName: "",
			local: "Østbygd",
			town: "Nordfjord",
			country: "Norway",
			placeName: "Østbygd, Nordfjord",
			people: [],
			firstDay: "",
			lastDay: "",
		},
		saved() {},
	});
	await settle();

	const labelInput = body.querySelector("[data-label]");
	assert.equal(labelInput.value, "Fjellveien 5, 6150 Nordfjord", "home mode strips trailing country");

	// Switching to venue mode updates the untouched default to the short street name.
	await click(body.querySelector('[data-mode="venue"]'));
	await settle();
	assert.equal(labelInput.value, "Fjellveien 5", "venue mode switches untouched default to short street");

	// Typing a custom name prevents subsequent mode switches from overwriting it.
	labelInput.value = "Kaffebaren";
	const inputEvent = { type: "input", target: labelInput };
	for (let node = labelInput; node; node = node.parentElement) {
		for (const listener of node.listeners.get("input") ?? []) listener(inputEvent);
	}
	await click(body.querySelector('[data-mode="area"]'));
	await click(body.querySelector('[data-mode="venue"]'));
	assert.equal(labelInput.value, "Kaffebaren", "manual edit is preserved across mode switches");

	// Saving a venue includes the resolved address.
	await click(body.querySelector('[data-act="save"]'));
	await settle();
	assert.equal(venuesAdded.length, 1);
	assert.equal(venuesAdded[0].payload.name, "Kaffebaren");
	assert.equal(venuesAdded[0].payload.address, "Fjellveien 5, 6150 Nordfjord");
});

test("details-actions whatplace passes structured place metadata to onWhatPlace", async () => {
	const received = [];
	const aside = document.createElement("aside");
	aside.innerHTML = '<button type="button" data-act="whatplace">Name this place</button>';
	const actions = createActions({
		aside,
		surfaces: [aside],
		hooks: { onWhatPlace: (args) => received.push(args) },
		has: (name) => name === "onWhatPlace",
		api: { leave: (fn) => fn(), veiled: () => false },
		state: {
			id: "m1",
			tile: { thumbnailUrl: "/t/1" },
			names: new Map([["p1", "Anna Berg"]]),
			detail: {
				faces: { people: [{ personId: "p1" }] },
				place: {
					state: "placed",
					ownPosition: true,
					position: { lat: 62.2, lon: 6.1 },
					placeHow: "gard",
					address: "Fjellveien 5, 6150 Nordfjord, Norway",
					feature: { name: "Soltoppen", kind: "mountain" },
					place: { id: "no:m:1", name: "Østbygd, Nordfjord", local: "Østbygd", town: "Nordfjord", country: "Norway" },
				},
			},
			editing: "",
			cache: {},
		},
		render() {},
		refresh() {},
	});
	actions.click({ target: aside.querySelector('[data-act="whatplace"]'), preventDefault() {} });
	assert.equal(received.length, 1);
	assert.deepEqual(
		{
			address: received[0].address,
			featureName: received[0].featureName,
			local: received[0].local,
			town: received[0].town,
			country: received[0].country,
			placeName: received[0].placeName,
			placeHow: received[0].placeHow,
			personIds: received[0].personIds,
		},
		{
			address: "Fjellveien 5, 6150 Nordfjord, Norway",
			featureName: "Soltoppen",
			local: "Østbygd",
			town: "Nordfjord",
			country: "Norway",
			placeName: "Østbygd, Nordfjord",
			placeHow: "gard",
			personIds: ["p1"],
		},
	);
});

test("openPhotoPlace forwards structured metadata from details-actions into the Name this place sheet and venue save", async () => {
	reverseHandler = async () => ({ results: [], source: null });
	postedIntents = [];
	body.replaceChildren();
	let savedCount = 0;
	const context = { engine, status() {}, go() {} };
	const aside = document.createElement("aside");
	aside.innerHTML = '<button type="button" data-act="whatplace">Name this place</button>';
	let openPromise = null;
	const actions = createActions({
		aside,
		surfaces: [aside],
		hooks: { onWhatPlace: (args) => { openPromise = openPhotoPlace(context, args); return openPromise; } },
		has: (name) => name === "onWhatPlace",
		api: { leave: (fn) => fn(), veiled: () => false },
		state: {
			id: "m1",
			tile: { thumbnailUrl: "/t/1" },
			names: new Map([["p1", "Anna Berg"]]),
			detail: {
				faces: { people: [{ personId: "p1" }] },
				place: {
					state: "placed",
					ownPosition: true,
					position: { lat: 62.2, lon: 6.1 },
					placeHow: "gard",
					address: "Fjellveien 5, 6150 Nordfjord, Norway",
					feature: { name: "Soltoppen", kind: "mountain" },
					place: { id: "no:m:1", name: "Østbygd, Nordfjord", local: "Østbygd", town: "Nordfjord", country: "Norway" },
				},
			},
			editing: "",
			cache: {},
		},
		render() {},
		refresh() { savedCount += 1; },
	});
	actions.click({ target: aside.querySelector('[data-act="whatplace"]'), preventDefault() {} });
	await openPromise;
	await settle();

	const labelInput = body.querySelector("[data-label]");
	assert.equal(body.querySelector('[data-mode].on')?.dataset.mode, "home", "with people present, sheet opens in home mode");
	assert.equal(labelInput.value, "Fjellveien 5, 6150 Nordfjord", "openPhotoPlace forwards address and country so home mode strips country");

	// Switching to venue mode uses the forwarded featureName ("Soltoppen"), not "Østbygd, Nordfjord".
	await click(body.querySelector('[data-mode="venue"]'));
	await settle();
	assert.equal(labelInput.value, "Soltoppen", "openPhotoPlace forwards featureName to venue mode default");

	// Saving as venue sends the forwarded country-stripped address even when reverse lookup returned empty.
	await click(body.querySelector('[data-act="save"]'));
	await settle();
	const venuePost = postedIntents.find((entry) => entry.path === "/intent/venues.add");
	assert.ok(venuePost, "venues.add intent was sent");
	assert.equal(venuePost.body.payload.name, "Soltoppen");
	assert.equal(venuePost.body.payload.address, "Fjellveien 5, 6150 Nordfjord");
	assert.equal(savedCount, 1);
});
