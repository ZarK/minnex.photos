import assert from "node:assert/strict";
import test from "node:test";
import { click, installDocument } from "./mini-dom.mjs";
import {
	ageGuideBounds,
	ageGuideEstimate,
	ageGuideHtml,
	ageGuidePeople,
	ageGuideSelectPerson,
	ageGuideStep,
	ageGuideSwitchUnit,
	createAgeGuideState,
	takenForm,
	takenOf,
} from "../../apps/web/src/photo/rows-taken.mjs";

const json = (body, status = 200) => ({
	ok: status >= 200 && status < 300,
	status,
	headers: { get: () => "application/json" },
	json: async () => body,
});

const tick = () => new Promise((resolve) => setTimeout(resolve, 20));
const plain = (html) => html.replace(/<[^>]+>/g, "");

function dispatch(element, type, extra = {}) {
	const event = {
		type,
		target: element,
		defaultPrevented: false,
		preventDefault() { this.defaultPrevented = true; },
		...extra,
	};
	const waits = [];
	for (let node = element; node; node = node.parentElement) {
		for (const listener of node.listeners.get(type) ?? []) waits.push(listener(event));
	}
	return Promise.all(waits);
}

// ---------- 1. Person birth-year extraction & auto-selection ----------

test("ageGuidePeople detects photo people with birth years, selects youngest first, skips pets/hidden, and lists library others", () => {
	const detail = {
		faces: {
			people: [{ personId: "p_dad" }, { personId: "p_elise" }, { personId: "p_noborn" }, { personId: "p_dog" }, { personId: "p_hidden" }],
			faces: [
				{ faceId: "f1", owner: { personId: "p_elise" }, attributes: { age: { tier2: true, est: 5.2, sd: 0.9 } } },
				{ faceId: "f2", owner: { personId: "p_dad" }, attributes: { age: { tier2: true, est: 33.0, sd: 3.1 } } },
			],
		},
	};
	const cards = new Map([
		["p_dad", { id: "p_dad", name: "Martin Aarflot", shortName: "Martin", born: "1978-03-11" }],
		["p_elise", { id: "p_elise", name: "Elise Aarflot", shortName: "Elise", born: "2006" }],
		["p_noborn", { id: "p_noborn", name: "Ola Nordmann", shortName: "Ola" }],
		["p_dog", { id: "p_dog", name: "Buster", kind: "animal", born: "2018" }],
		["p_hidden", { id: "p_hidden", name: "Hidden Person", hidden: true, born: "2010" }],
	]);
	const library = [
		{ id: "p_dad", name: "Martin Aarflot", born: "1978-03-11", photoCount: 120 },
		{ id: "p_elise", name: "Elise Aarflot", born: "2006", photoCount: 95 },
		{ id: "p_grandma", name: "Astrid Berg", born: "1949-09-02", photoCount: 80 },
		{ id: "p_cousin", name: "Sander Holm", born: "2003", photoCount: 40 },
		{ id: "p_other_noborn", name: "Kari Lie", photoCount: 200 },
		{ id: "p_removed", name: "Removed", state: "removed", born: "1990", photoCount: 500 },
		{ id: "p_cat", name: "Milo", kind: "pet", born: "2019", photoCount: 50 },
	];

	const data = ageGuidePeople(detail, cards, library);
	assert.deepEqual(data.inPhotoWithBirth.map((p) => p.id), ["p_elise", "p_dad"], "youngest person in photo comes first");
	assert.deepEqual(data.inPhotoWithoutBirth.map((p) => p.id), ["p_noborn"]);
	assert.deepEqual(data.otherWithBirth.map((p) => p.id), ["p_grandma", "p_cousin"], "other library people with birth years are sorted by photoCount and exclude pets/removed/photo people");
	assert.deepEqual(data.inPhotoWithBirth[0].faceAge, { unit: "years", value: 5 });

	const undated = takenOf({ values: { capturedAt: null, capturedAtPrecision: "unknown" } }, {});
	const state = createAgeGuideState(detail, data, undated, { thisYear: 2026, open: true });
	assert.equal(state.personId, "p_elise", "auto-selects youngest person in photo with a birth year");
	assert.equal(state.unit, "years");
	assert.equal(state.value, 5, "seeds age from Tier 2 face-age reading when present");
	assert.equal(state.yearPrecision, "about");
});

// ---------- 2. Live age -> Around YYYY math, infant < 1, 0-110, precision & save payloads ----------

test("ageGuideEstimate computes exact Rough Sort math and Around YYYY labels for years, year/range precision, and 0-110", () => {
	const elise = { id: "p_elise", name: "Elise Aarflot", shortName: "Elise", born: "2006", died: null };
	const martin = { id: "p_dad", name: "Martin Aarflot", shortName: "Martin", born: "1978", died: null };

	// Standard: Born 2006 + age 5 -> Around 2011 (canonical age command payload)
	const est5 = ageGuideEstimate(
		{ open: true, personId: "p_elise", unit: "years", value: 5, yearPrecision: "about", babyPrecision: "month" },
		elise,
		{ others: [elise, martin], maxYear: 2026 },
	);
	assert.equal(est5.valid, true);
	assert.equal(est5.label, "Around 2011");
	assert.equal(est5.calcLine, "Born 2006 + age 5 → Around 2011");
	assert.deepEqual(est5.rough, { precision: "about", year: 2011 });
	assert.deepEqual(est5.spec, {
		command: "setRoughDate",
		kind: "age",
		personId: "p_elise",
		months: 60,
		payload: { why: "age", age: { personId: "p_elise", months: 60 } },
		rough: { precision: "about", year: 2011 },
		label: "Around 2011",
	});
	assert.deepEqual(est5.crossChecks, [{ name: "Martin", text: "Martin ~33", warn: false }]);

	// Exact year precision -> 2011 (rough payload)
	const estYear = ageGuideEstimate(
		{ open: true, personId: "p_elise", unit: "years", value: 5, yearPrecision: "year" },
		elise,
		{ maxYear: 2026 },
	);
	assert.equal(estYear.label, "2011");
	assert.equal(estYear.calcLine, "Born 2006 + age 5 → 2011");
	assert.deepEqual(estYear.spec, {
		command: "setRoughDate",
		kind: "rough",
		payload: { precision: "year", year: 2011 },
		rough: { precision: "year", year: 2011 },
		label: "2011",
	});

	// Range precision -> 2010–2012 (rough payload)
	const estRange = ageGuideEstimate(
		{ open: true, personId: "p_elise", unit: "years", value: 5, yearPrecision: "range" },
		elise,
		{ maxYear: 2026 },
	);
	assert.equal(estRange.label, "2010–2012");
	assert.equal(estRange.calcLine, "Born 2006 + age 5 → 2010–2012");
	assert.deepEqual(estRange.spec.payload, { precision: "range", fromYear: 2010, toYear: 2012 });

	// Age 0 & 1 supported in years mode
	const est0 = ageGuideEstimate(
		{ open: true, personId: "p_elise", unit: "years", value: 0, yearPrecision: "about" },
		elise,
		{ maxYear: 2026 },
	);
	assert.equal(est0.valid, true);
	assert.equal(est0.label, "Around 2006");
	assert.equal(est0.calcLine, "Born 2006 + age 0 → Around 2006");
	assert.deepEqual(est0.spec.payload, { precision: "about", year: 2006 });

	const est0Exact = ageGuideEstimate(
		{ open: true, personId: "p_elise", unit: "years", value: 0, yearPrecision: "year" },
		elise,
		{ maxYear: 2026 },
	);
	assert.equal(est0Exact.label, "2006");
	assert.deepEqual(est0Exact.spec.payload, { why: "age", age: { personId: "p_elise", months: 0 } });

	const est1 = ageGuideEstimate(
		{ open: true, personId: "p_elise", unit: "years", value: 1, yearPrecision: "about" },
		elise,
		{ maxYear: 2026 },
	);
	assert.equal(est1.label, "Around 2007");
	assert.equal(est1.calcLine, "Born 2006 + age 1 → Around 2007");

	// Age 110 supported (upper bound)
	const ancestor = { id: "p_old", name: "Olav", born: "1910", died: null };
	const est110 = ageGuideEstimate(
		{ open: true, personId: "p_old", unit: "years", value: 110, yearPrecision: "about" },
		ancestor,
		{ maxYear: 2026 },
	);
	assert.equal(est110.valid, true);
	assert.equal(est110.label, "Around 2020");
	assert.deepEqual(est110.spec.payload, { why: "age", age: { personId: "p_old", months: 1320 } });
});

test("ageGuideEstimate handles infant/toddler 0–23 mo for both full birth dates and year-only birth dates", () => {
	const fullBorn = { id: "p_baby", name: "Nora Berg", shortName: "Nora", born: "2006-05-14" };
	const yearOnly = { id: "p_yr", name: "Liam Berg", shortName: "Liam", born: "2006" };

	// Full birth date + 6 months -> November 2006 (canonical age payload)
	const mo6 = ageGuideEstimate(
		{ open: true, personId: "p_baby", unit: "months", value: 6, babyPrecision: "month" },
		fullBorn,
		{ maxYear: 2026 },
	);
	assert.equal(mo6.valid, true);
	assert.equal(mo6.label, "November 2006");
	assert.equal(mo6.calcLine, "Born May 2006 + 6 mo → November 2006");
	assert.deepEqual(mo6.spec.payload, { why: "age", age: { personId: "p_baby", months: 6 } });

	// Full birth date + newborn (0 mo) -> May 2006
	const mo0 = ageGuideEstimate(
		{ open: true, personId: "p_baby", unit: "months", value: 0, babyPrecision: "month" },
		fullBorn,
		{ maxYear: 2026 },
	);
	assert.equal(mo0.label, "May 2006");
	assert.equal(mo0.calcLine, "Born May 2006 + newborn → May 2006");
	assert.deepEqual(mo0.spec.payload, { why: "age", age: { personId: "p_baby", months: 0 } });

	// Year-only birth + 6 months -> 2006–2007 (never fabricates a month, matches Rough Sort)
	const yrMo6 = ageGuideEstimate(
		{ open: true, personId: "p_yr", unit: "months", value: 6, babyPrecision: "month" },
		yearOnly,
		{ maxYear: 2026 },
	);
	assert.equal(yrMo6.label, "2006–2007");
	assert.equal(yrMo6.calcLine, "Born 2006 + 6 mo → 2006–2007");
	assert.deepEqual(yrMo6.spec.payload, { why: "age", age: { personId: "p_yr", months: 6 } });

	// Year-only birth + 0 months -> 2006
	const yrMo0 = ageGuideEstimate(
		{ open: true, personId: "p_yr", unit: "months", value: 0, babyPrecision: "month" },
		yearOnly,
		{ maxYear: 2026 },
	);
	assert.equal(yrMo0.label, "2006");
	assert.deepEqual(yrMo0.spec.payload, { why: "age", age: { personId: "p_yr", months: 0 } });
});

test("ageGuideBounds, stepping, unit switching, and person selection respect birth/death/future limits", () => {
	const deceased = { id: "p_gm", name: "Signe", born: "1925", died: "2010" };
	const bounds = ageGuideBounds(deceased, { maxYear: 2026 });
	assert.equal(bounds.minYears, 0);
	assert.equal(bounds.maxYears, 85, "caps max years at death year");

	const newborn2026 = { id: "p_new", name: "Baby", born: "2026-08-01" };
	const b2026 = ageGuideBounds(newborn2026, { maxYear: 2026 });
	assert.equal(b2026.maxYears, 0);
	assert.equal(b2026.maxMonths, 4, "caps months so estimate stays within 2026");

	// Switching years <-> months remembers prior value
	const elise = { id: "p_elise", name: "Elise", born: "2006-05-14" };
	const s0 = { open: true, personId: "p_elise", unit: "years", value: 5, yearPrecision: "about", babyPrecision: "month", lastYears: null, lastMonths: null };
	const stepped = ageGuideStep(s0, 1, elise, { maxYear: 2026 });
	assert.equal(stepped.value, 6);
	const inMo = ageGuideSwitchUnit(stepped, "months", elise, { maxYear: 2026 });
	assert.equal(inMo.unit, "months");
	assert.equal(inMo.lastYears, 6);
	const backYr = ageGuideSwitchUnit({ ...inMo, value: 9 }, "years", elise, { maxYear: 2026 });
	assert.equal(backYr.unit, "years");
	assert.equal(backYr.value, 6, "restores prior years value cleanly when toggling back");
	assert.equal(backYr.lastMonths, 9);

	// Selecting another person without faceAge preserves the current implied year
	const dad = { id: "p_dad", name: "Martin", born: "1978" };
	const peopleData = { inPhotoWithBirth: [elise, dad], inPhotoWithoutBirth: [], otherWithBirth: [], allWithBirth: [elise, dad] };
	const undated = takenOf({ values: { capturedAt: null, capturedAtPrecision: "unknown" } }, {});
	const switched = ageGuideSelectPerson(s0, "p_dad", peopleData, undated, { maxYear: 2026 });
	assert.equal(switched.personId, "p_dad");
	assert.equal(switched.unit, "years");
	assert.equal(switched.value, 33, "2011 - 1978 = 33 preserves implied year when switching person");
});

// ---------- 3. Fallback & missing birth-year hints ----------

test("ageGuideHtml shows calm hints when photo people or library lack birth years, and keeps closed state compact", () => {
	const undated = takenOf({ values: { capturedAt: null, capturedAtPrecision: "unknown" } }, {});

	// Closed state: only the understated toggle, no guide panel
	const closedHtml = takenForm(undated, [], { shownDate: "" });
	assert.match(closedHtml, /data-testid="age-guide-toggle"/);
	assert.match(closedHtml, /aria-expanded="false"/);
	assert.doesNotMatch(closedHtml, /data-testid="age-guide-panel"/);

	// Photo has named person without birth year, and library has no one with birth year
	const missingOnly = {
		inPhotoWithBirth: [],
		inPhotoWithoutBirth: [{ id: "p_ola", name: "Ola Nordmann", shortName: "Ola", born: null }],
		otherWithBirth: [],
		allWithBirth: [],
	};
	const hintHtml = ageGuideHtml({ open: true, personId: null }, missingOnly, { canOpenPerson: true, maxYear: 2026 });
	assert.match(plain(hintHtml), /Ola doesn’t have a birth year yet\. Add a birth year on their People page to date by their age\./);
	assert.match(hintHtml, /data-act="person" data-arg="p_ola"/, "links photo person to their People page when allowed");
	assert.doesNotMatch(hintHtml, /data-testid="age-guide-apply"/);

	// Photo has named person without birth year, but library has someone else with a birth year
	const withLibraryFallback = {
		inPhotoWithBirth: [],
		inPhotoWithoutBirth: [{ id: "p_ola", name: "Ola Nordmann", shortName: "Ola", born: null }],
		otherWithBirth: [{ id: "p_sara", name: "Sara Berg", shortName: "Sara", born: "1995", bornYear: 1995 }],
		allWithBirth: [{ id: "p_sara", name: "Sara Berg", shortName: "Sara", born: "1995", bornYear: 1995 }],
	};
	const fallbackHtml = ageGuideHtml({ open: true, personId: null }, withLibraryFallback, { canOpenPerson: false, maxYear: 2026 });
	assert.match(plain(fallbackHtml), /Add a birth year on their People page to date by their age/);
	assert.match(fallbackHtml, /Choose someone with a birth year/);
	assert.match(fallbackHtml, /Sara Berg \(b\. 1995\)/);

	// No named people in photo and nobody in library has a birth year
	const emptyHtml = ageGuideHtml({ open: true, personId: null }, { inPhotoWithBirth: [], inPhotoWithoutBirth: [], otherWithBirth: [], allWithBirth: [] }, { maxYear: 2026 });
	assert.match(plain(emptyHtml), /No one has a birth year yet\. Add a birth year on their People page to date by their age\./);
});

// ---------- 4. End-to-end Details integration: expand, calculate, save, undo, header & row update, error recovery ----------

test("end-to-end details.mjs: Guide with age opens inline, loads library people lazily, saves Around YYYY with Undo, and updates header & Details", async () => {
	const body = installDocument();
	const { createDetails } = await import("../../apps/web/src/photo/details.mjs");

	let currentCapturedAt = null;
	let failNextWrite = false;
	const requests = [];
	const writes = [];
	const undos = [];
	const statuses = [];
	const wroteIds = [];

	globalThis.fetch = async (url, options = {}) => {
		const path = String(url).replace("/api/app", "");
		const method = options.method ?? "GET";
		if (path.startsWith("/events")) return new Promise(() => {});
		requests.push(`${method} ${path}`);

		if (method === "POST" && path === "/people/cards") {
			return json({
				people: [
					{ id: "p_dad", name: "Martin Aarflot", shortName: "Martin", born: "1978" },
					{ id: "p_elise", name: "Elise Aarflot", shortName: "Elise", born: "2006" },
				],
			});
		}
		if (method === "GET" && path.startsWith("/people?")) {
			return json({
				page: { total: 3 },
				people: [
					{ id: "p_dad", name: "Martin Aarflot", shortName: "Martin", born: "1978", photoCount: 100 },
					{ id: "p_elise", name: "Elise Aarflot", shortName: "Elise", born: "2006", photoCount: 90 },
					{ id: "p_grandma", name: "Astrid Berg", shortName: "Astrid", born: "1949", photoCount: 60 },
				],
			});
		}
		if (method === "GET" && path.startsWith("/minnex-items/m_old?")) {
			return json({
				minnexItem: {
					state: "active",
					listing: { minnexItemId: "m_old" },
					values: currentCapturedAt
						? { effective: { capturedAt: currentCapturedAt } }
						: { capturedAt: null, capturedAtPrecision: "unknown" },
					faces: {
						people: [{ personId: "p_dad" }, { personId: "p_elise" }],
						faces: [
							{ faceId: "f1", owner: { personId: "p_elise" }, attributes: { age: { tier2: true, est: 4.1, sd: 0.9 } } },
							{ faceId: "f2", owner: { personId: "p_dad" } },
						],
						unnamed: [],
					},
					history: [],
					historyTotal: 0,
					fileCopies: [],
					intent: { values: {} },
				},
			});
		}
		if (method === "POST" && path === "/intent/setRoughDate") {
			if (failNextWrite) {
				failNextWrite = false;
				return json({ error: { code: "write_failed", message: "Could not save right now." } }, 500);
			}
			const reqBody = JSON.parse(options.body);
			writes.push(reqBody);
			// Simulate backend RoughDateFromAge result updating effective capturedAt.
			if (reqBody.payload?.why === "age" && reqBody.payload.age?.personId === "p_elise") {
				const yr = 2006 + Math.round(reqBody.payload.age.months / 12);
				currentCapturedAt = {
					local: `${yr}-07-01T12:00:00`,
					precision: "about",
					source: "user",
					roughDate: { precision: "about", year: yr },
				};
			}
			return json({ changeSetId: `cs_${writes.length}` });
		}
		if (method === "POST" && path === "/intent/undo") {
			const reqBody = JSON.parse(options.body);
			undos.push(reqBody);
			currentCapturedAt = null;
			return json({ ok: true });
		}
		return json({});
	};

	const aside = document.createElement("aside");
	const caption = document.createElement("div");
	body.replaceChildren(aside, caption);

	let details;
	details = createDetails(aside, {
		caption,
		hooks: {
			onPerson() {},
			onStatus: (message, undo) => statuses.push({ message, undo }),
		},
		veiled: () => false,
		close() {},
		follow() {},
		changed: () => details.refresh(),
		detailChanged() {},
		wrote: (csId) => wroteIds.push(csId),
		isStackTile: () => false,
		stackCount: () => 0,
		layout: () => ({ order: [], hidden: [], start: "open" }),
	});

	await details.show("m_old", {});
	assert.match(aside.innerHTML, /<h2>No date<\/h2>/);
	assert.ok(!requests.some((r) => r.startsWith("GET /people?")), "does not fetch library people before Guide with age is opened");

	// Open Taken date editor
	const editBtn = aside.querySelector('[data-act="edit"][data-arg="taken"]');
	assert.ok(editBtn);
	await click(editBtn);
	assert.ok(aside.querySelector('form[data-form="taken"]'));
	assert.ok(aside.querySelector('[data-testid="age-guide-toggle"]'));
	assert.equal(aside.querySelector('[data-testid="age-guide-panel"]'), null, "Guide with age starts collapsed");
	assert.ok(!requests.some((r) => r.startsWith("GET /people?")), "still does not fetch library people while Guide with age is collapsed");

	// Expand Guide with age -> auto-selects Elise (born 2006, youngest in photo, face age ~4)
	await click(aside.querySelector('[data-testid="age-guide-toggle"]'));
	await tick();
	assert.ok(aside.querySelector('[data-testid="age-guide-panel"]'));
	assert.ok(requests.some((r) => r.startsWith("GET /people?")), "lazily loads library people when expanded");
	assert.match(aside.querySelector('[data-testid="age-guide-person"]').innerHTML, /Astrid Berg \(b\. 1949\)/, "dropdown includes other library people with birth years");
	assert.equal(aside.querySelector('[data-testid="age-guide-calc"]').textContent, "Born 2006 + age 4 → Around 2010");
	assert.equal(aside.querySelector('[data-testid="age-guide-apply"]').textContent, "Use Around 2010");

	// Click + button to step from age 4 -> age 5 (Born 2006 + age 5 -> Around 2011)
	await click(aside.querySelector('[data-age-guide="step"][data-age-delta="1"]'));
	assert.equal(aside.querySelector('[data-testid="age-guide-calc"]').textContent, "Born 2006 + age 5 → Around 2011");
	assert.equal(aside.querySelector('[data-testid="age-guide-apply"]').textContent, "Use Around 2011");
	assert.match(aside.querySelector("[data-age-guide-cross]").textContent, /Martin ~33/);

	// Live numeric input updates in place without rebuilding the form
	const numInput = aside.querySelector('[data-age-guide="number"]');
	numInput.value = "7";
	await dispatch(numInput, "input");
	assert.equal(aside.querySelector('[data-testid="age-guide-calc"]').textContent, "Born 2006 + age 7 → Around 2013");
	assert.equal(aside.querySelector('[data-testid="age-guide-apply"]').textContent, "Use Around 2013");

	// Live slider input back to 5
	const slider = aside.querySelector('[data-age-guide="range"]');
	slider.value = "5";
	await dispatch(slider, "input");
	assert.equal(aside.querySelector('[data-testid="age-guide-calc"]').textContent, "Born 2006 + age 5 → Around 2011");

	// Verify write failure keeps panel open and shows error feedback
	failNextWrite = true;
	await click(aside.querySelector('[data-testid="age-guide-apply"]'));
	await tick();
	assert.ok(aside.querySelector('[data-testid="age-guide-panel"]'), "panel stays open on save failure");
	assert.equal(aside.querySelector('[data-testid="age-guide-apply"]').disabled, false, "save button re-enables after error");
	assert.equal(statuses.at(-1).message, "Could not save right now.");

	// Save Around 2011 -> writes setRoughDate with canonical age payload, closes form, updates header & Details!
	await click(aside.querySelector('[data-testid="age-guide-apply"]'));
	await tick();
	assert.equal(writes.length, 1);
	assert.deepEqual(writes[0], {
		targets: ["m_old"],
		payload: { why: "age", age: { personId: "p_elise", months: 60 } },
		surface: "photo_view",
	});
	assert.deepEqual(wroteIds, ["cs_1"]);
	assert.equal(aside.querySelector('form[data-form="taken"]'), null, "Taken form closes after saving");
	assert.match(aside.innerHTML, /<h2>Around 2011<\/h2>/, "photo Details header updates to Around 2011");
	assert.match(caption.innerHTML, /Around 2011/, "photo caption updates to Around 2011");
	assert.equal(statuses.at(-1).message, "Date set to Around 2011.");
	assert.equal(typeof statuses.at(-1).undo, "function", "provides undo handler");

	// Exercise Undo callback -> calls /intent/undo and restores No date cleanly
	await statuses.at(-1).undo();
	await tick();
	assert.deepEqual(undos, [{ payload: { changeSetId: "cs_1" }, surface: "photo_view" }]);
	assert.match(aside.innerHTML, /<h2>No date<\/h2>/, "undo restores undated header");

	details.destroy();
});

test("end-to-end details.mjs: choosing a library person from the dropdown and switching to exact Year saves rough year payload", async () => {
	const body = installDocument();
	const { createDetails } = await import("../../apps/web/src/photo/details.mjs");

	const writes = [];
	globalThis.fetch = async (url, options = {}) => {
		const path = String(url).replace("/api/app", "");
		const method = options.method ?? "GET";
		if (path.startsWith("/events")) return new Promise(() => {});
		if (method === "POST" && path === "/people/cards") return json({ people: [] });
		if (method === "GET" && path.startsWith("/people?")) {
			return json({
				page: { total: 1 },
				people: [{ id: "p_sara", name: "Sara Berg", shortName: "Sara", born: "1990", photoCount: 42 }],
			});
		}
		if (method === "GET" && path.startsWith("/minnex-items/m_empty?")) {
			return json({
				minnexItem: {
					state: "active",
					listing: { minnexItemId: "m_empty" },
					values: { capturedAt: null, capturedAtPrecision: "unknown" },
					faces: { people: [], faces: [], unnamed: [] },
					history: [],
					historyTotal: 0,
					fileCopies: [],
					intent: { values: {} },
				},
			});
		}
		if (method === "POST" && path === "/intent/setRoughDate") {
			writes.push(JSON.parse(options.body));
			return json({ changeSetId: "cs_yr" });
		}
		return json({});
	};

	const aside = document.createElement("aside");
	const caption = document.createElement("div");
	body.replaceChildren(aside, caption);

	const details = createDetails(aside, {
		caption,
		hooks: { onStatus() {} },
		veiled: () => false,
		close() {},
		follow() {},
		changed() {},
		detailChanged() {},
		isStackTile: () => false,
		stackCount: () => 0,
		layout: () => ({ order: [], hidden: [], start: "open" }),
	});

	await details.show("m_empty", {});
	await click(aside.querySelector('[data-act="edit"][data-arg="taken"]'));
	await click(aside.querySelector('[data-testid="age-guide-toggle"]'));
	await tick();

	// Select Sara from the dropdown
	const select = aside.querySelector('[data-testid="age-guide-person"]');
	assert.ok(select);
	select.value = "p_sara";
	await dispatch(select, "change");

	assert.equal(aside.querySelector('[data-testid="age-guide-calc"]').textContent, "Born 1990 + age 5 → Around 1995");

	// Switch precision pill to Year -> 1995
	await click(aside.querySelector('[data-age-guide="prec"][data-age-prec="year"]'));
	assert.equal(aside.querySelector('[data-testid="age-guide-calc"]').textContent, "Born 1990 + age 5 → 1995");
	assert.equal(aside.querySelector('[data-testid="age-guide-apply"]').textContent, "Use 1995");

	await click(aside.querySelector('[data-testid="age-guide-apply"]'));
	await tick();
	assert.deepEqual(writes[0], {
		targets: ["m_empty"],
		payload: { precision: "year", year: 1995 },
		surface: "photo_view",
	});

	details.destroy();
});
