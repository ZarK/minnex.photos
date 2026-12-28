import assert from "node:assert/strict";
import test from "node:test";

import {
	afterDeathAtDate,
	ageAtDate,
	detectDatedPhotoAgeHint,
	evaluateFaceAge,
	formatEstimatedAge,
	parseIsoDateParts,
} from "../../apps/web/src/people/face-age.mjs";
import { faceAgeBadge, faceTitle } from "../../apps/web/src/people/faces-model.mjs";
import { peopleRows } from "../../apps/web/src/photo/rows-place.mjs";
import { takenOf, takenSource, undatedAgeHint } from "../../apps/web/src/photo/rows-taken.mjs";
import { click, installDocument } from "./mini-dom.mjs";

const plain = (html) => html.replace(/<[^>]+>/g, "").replace(/&amp;/g, "&");
const settle = async (rounds = 25) => {
	for (let n = 0; n < rounds; n += 1) await new Promise((resolve) => setImmediate(resolve));
};

test("parseIsoDateParts parses YYYY, YYYY-MM, YYYY-MM-DD, and ISO timestamps and rejects invalid inputs", () => {
	assert.deepEqual(
		{ year: parseIsoDateParts("2007").year, month: parseIsoDateParts("2007").month, day: parseIsoDateParts("2007").day, precision: parseIsoDateParts("2007").precision },
		{ year: 2007, month: null, day: null, precision: "year" },
	);
	assert.deepEqual(
		{ year: parseIsoDateParts("2007-07").year, month: parseIsoDateParts("2007-07").month, day: parseIsoDateParts("2007-07").day, precision: parseIsoDateParts("2007-07").precision },
		{ year: 2007, month: 7, day: null, precision: "month" },
	);
	const ts = parseIsoDateParts("2007-07-22T11:21:00+02:00");
	assert.equal(ts.year, 2007);
	assert.equal(ts.month, 7);
	assert.equal(ts.day, 22);
	assert.equal(ts.precision, "day");

	assert.equal(parseIsoDateParts(null), null);
	assert.equal(parseIsoDateParts(""), null);
	assert.equal(parseIsoDateParts("2007-13-01"), null);
	assert.equal(parseIsoDateParts("2007-02-30"), null);
	assert.equal(parseIsoDateParts("not-a-date"), null);
});

test("ageAtDate formats newborn, months, years, compact years, year-only dates, and before-birth states", () => {
	// Newborn (< 1 mo) and slight negative within 0.25 yr tolerance
	const nb = ageAtDate("2007-07-22", "2007-08-05");
	assert.equal(nb.beforeBirth, false);
	assert.equal(nb.months, 0);
	assert.equal(nb.label, "newborn");

	const nearBirth = ageAtDate("2007-07-22", "2007-07-10");
	assert.equal(nearBirth.beforeBirth, false);
	assert.equal(nearBirth.label, "newborn");

	// Months (0–23 mo)
	const mo11 = ageAtDate("2007-07-22", "2008-06-25");
	assert.equal(mo11.beforeBirth, false);
	assert.equal(mo11.months, 11);
	assert.equal(mo11.label, "11 mo");
	assert.equal(ageAtDate("2007-07-22", "2008-06-25", { compact: true }).label, "11 mo");

	const mo18 = ageAtDate("2007-07-22", "2009-01-25");
	assert.equal(mo18.months, 18);
	assert.equal(mo18.label, "18 mo");

	// >= 2 yrs: full vs compact
	const yrs3 = ageAtDate("2004-05-10", "2007-07-22T11:21:00");
	assert.equal(yrs3.beforeBirth, false);
	assert.equal(yrs3.label, "3 yrs");
	assert.equal(ageAtDate("2004-05-10", "2007-07-22T11:21:00", { compact: true }).label, "3");

	const adult = ageAtDate("1970-01-15", "2007-07-22", { compact: true });
	assert.equal(adult.label, "37");

	// Before birth (< -0.25 yrs)
	const before = ageAtDate("2007-07-22", "2007-03-01");
	assert.equal(before.beforeBirth, true);
	assert.equal(before.label, "not born yet");
	assert.ok(before.years < -0.25);

	// Year-only birthdates: never falsely "not born yet" in the birth year itself
	const sameYr = ageAtDate("2007", "2007-02-10");
	assert.equal(sameYr.beforeBirth, false);
	assert.equal(sameYr.label, "< 1 yr");
	assert.equal(ageAtDate("2007", "2007-02-10", { compact: true }).label, "<1");

	const yrBefore = ageAtDate("2007", "2006-05-01");
	assert.equal(yrBefore.beforeBirth, true);
	assert.equal(yrBefore.label, "not born yet");

	const yrAdult = ageAtDate("1970", "2007-07-22");
	assert.equal(yrAdult.beforeBirth, false);
	assert.equal(yrAdult.label, "~37 yrs");
	assert.equal(ageAtDate("1970", "2007-07-22", { compact: true }).label, "~37");

	// After death (> 90 days)
	assert.equal(afterDeathAtDate("2020-04-01", "2020-06-15"), false);
	assert.equal(afterDeathAtDate("2020-04-01", "2020-07-15"), true);
	assert.equal(afterDeathAtDate("2020", "2021-01-15"), false);
	assert.equal(afterDeathAtDate("2020", "2021-06-01"), true);

	// formatEstimatedAge
	assert.equal(formatEstimatedAge(0.92), "~11 mo");
	assert.equal(formatEstimatedAge(1.5), "~18 mo");
	assert.equal(formatEstimatedAge(2.0), "~2 yrs");
	assert.equal(formatEstimatedAge(37.4), "~37 yrs");
	assert.equal(formatEstimatedAge(null), "");
	assert.equal(formatEstimatedAge(undefined), "");
	assert.equal(formatEstimatedAge(""), "");
});

test("evaluateFaceAge detects mismatches conservatively without false positives on normal or high-sd readings", () => {
	// Normal match: no mismatch
	const ok = evaluateFaceAge({
		born: "2007-07-22",
		capturedAt: "2008-06-25",
		ageAttr: { tier2: true, est: 0.9, sd: 0.5 },
	});
	assert.equal(ok.ageLabel, "11 mo");
	assert.equal(ok.estLabel, "~11 mo");
	assert.equal(ok.mismatch, null);

	// Normal adult variance (diff 10 < 12): no mismatch
	const adultOk = evaluateFaceAge({
		born: "1985-05-01",
		capturedAt: "2020-05-01",
		ageAttr: { tier2: true, est: 25, sd: 2.5 },
	});
	assert.equal(adultOk.mismatch, null);

	// Toddler face tagged on a 19-year-old -> strong mismatch
	const toddlerOn19 = evaluateFaceAge({
		born: "2007-07-22",
		capturedAt: "2026-12-20",
		ageAttr: { tier2: true, est: 2.0, sd: 0.8 },
	});
	assert.ok(toddlerOn19.mismatch);
	assert.equal(toddlerOn19.mismatch.reason, "age_mismatch");
	assert.equal(toddlerOn19.mismatch.shortBadge, "Would be 19 · looks ~2");
	assert.match(toddlerOn19.mismatch.detailText, /Would be 19 · face looks ~2/);
	assert.equal(toddlerOn19.mismatch.impliedYear, 2010);

	// Adult face tagged on a 2-year-old -> strong mismatch
	const adultOnToddler = evaluateFaceAge({
		born: "2020-01-10",
		capturedAt: "2022-03-10",
		ageAttr: { tier2: true, est: 18, sd: 3.5 },
	});
	assert.equal(adultOnToddler.mismatch?.reason, "age_mismatch");

	// High-sd uncertain reading -> NO false positive
	const uncertain = evaluateFaceAge({
		born: "2007-07-22",
		capturedAt: "2026-12-20",
		ageAttr: { tier2: true, est: 2.0, sd: 10.0 },
	});
	assert.equal(uncertain.mismatch, null);

	// Null est on tier2 attribute must never coerce to 0
	const nullEst = evaluateFaceAge({
		born: "2007-07-22",
		capturedAt: "2026-12-20",
		ageAttr: { tier2: true, est: null, sd: null },
	});
	assert.equal(nullEst.estLabel, "");
	assert.equal(nullEst.mismatch, null);

	// Non-tier2 attribute -> ignored for client-side age mismatch
	const tier1 = evaluateFaceAge({
		born: "2007-07-22",
		capturedAt: "2026-12-20",
		ageAttr: { tier2: false, est: 2.0, sd: 0.8 },
	});
	assert.equal(tier1.estLabel, "");
	assert.equal(tier1.mismatch, null);

	// Before birth
	const before = evaluateFaceAge({
		born: "2008-03-15",
		capturedAt: "2007-07-22",
	});
	assert.equal(before.mismatch?.reason, "before_birth");
	assert.equal(before.mismatch?.shortBadge, "Not born yet");
	assert.equal(before.mismatch?.detailText, "Not born yet in Jul 2007");

	// After death
	const after = evaluateFaceAge({
		born: "1940-01-01",
		died: "2018-05-10",
		capturedAt: "2020-08-12",
	});
	assert.equal(after.mismatch?.reason, "after_death");
	assert.equal(after.mismatch?.shortBadge, "After death");
	assert.equal(after.mismatch?.detailText, "After death (Aug 2020)");

	// Server ageCheck takes precedence
	const fromServer = evaluateFaceAge({
		capturedAt: "2026-12-20",
		ageCheck: { reason: "age_mismatch", expectedAge: 19, estimatedAge: 2.1, estimatedSd: 0.8 },
	});
	assert.equal(fromServer.mismatch?.reason, "age_mismatch");
	assert.equal(fromServer.mismatch?.shortBadge, "Would be 19 · looks ~2");
});

test("detectDatedPhotoAgeHint distinguishes multi-person wrong date (~2009), single-person mismatch, and normal ages", () => {
	// 1. Exact Snapchat toddler snow-photo case: 3 toddlers dated 20 Dec 2026 -> likely_wrong_date ~2009
	const cards = new Map([
		["p1", { id: "p1", name: "Elise Aarflot", shortName: "Elise", born: "2007-02-15" }],
		["p2", { id: "p2", name: "Ådne Aarflot", shortName: "Ådne", born: "2007-03-10" }],
		["p3", { id: "p3", name: "Ingeborg Holm", shortName: "Ingeborg", born: "2007-04-05" }],
		["p4", { id: "p4", name: "Einar Yngve Aarflot", shortName: "Einar", born: "1970-01-15" }],
		["pet1", { id: "pet1", name: "Rex", kind: "animal", born: "2020-01-01" }],
	]);
	const snowDetail = {
		values: { effective: { capturedAt: { local: "2026-12-20T14:15:00", precision: "datetime", source: "file_date" } } },
		faces: {
			faces: [
				{ faceId: "f1", owner: { personId: "p1" }, attributes: { age: { tier2: true, est: 2.0, sd: 0.7 } } },
				{ faceId: "f2", owner: { personId: "p2" }, attributes: { age: { tier2: true, est: 2.1, sd: 0.8 } } },
				{ faceId: "f3", owner: { personId: "p3" }, attributes: { age: { tier2: true, est: 1.9, sd: 0.7 } } },
			],
		},
	};
	const snowHint = detectDatedPhotoAgeHint(snowDetail, cards);
	assert.ok(snowHint);
	assert.equal(snowHint.kind, "likely_wrong_date");
	assert.equal(snowHint.impliedYear, 2009);
	assert.equal(snowHint.peopleSummary, "Elise, Ådne & Ingeborg look ~2 yrs here");
	assert.equal(snowHint.text, "Date may be off — looks like ~2009 (Elise, Ådne & Ingeborg ~2 yrs)");

	// 2. Single wrong sibling dated Jul 2007 (Elise is fine; someone born 2008-09 is tagged -> before_birth -> person_or_date)
	const cardsWithSibling = new Map([
		...cards,
		["p5", { id: "p5", name: "Sverre Aarflot", shortName: "Sverre", born: "2008-09-12" }],
	]);
	const singleWrong = {
		values: { effective: { capturedAt: { local: "2007-07-22T11:21:00", precision: "datetime", source: "camera" } } },
		faces: {
			faces: [
				{ faceId: "f1", owner: { personId: "p1" }, attributes: { age: { tier2: true, est: 0.5, sd: 0.4 } } },
				{ faceId: "f2", owner: { personId: "p5" }, attributes: { age: { tier2: true, est: 2.0, sd: 0.8 } } },
			],
		},
	};
	const singleHint = detectDatedPhotoAgeHint(singleWrong, cardsWithSibling);
	assert.ok(singleHint);
	assert.equal(singleHint.kind, "person_or_date");
	assert.equal(singleHint.personName, "Sverre");
	assert.match(singleHint.text, /Sverre wasn't born yet in Jul 2007/);

	// 2b. Single age mismatch on 2026 photo -> Elise would be 19 here, looks ~2
	const singleAge = {
		values: { effective: { capturedAt: { local: "2026-12-20T14:15:00", precision: "datetime", source: "camera" } } },
		faces: {
			faces: [
				{ faceId: "f1", owner: { personId: "p1" }, attributes: { age: { tier2: true, est: 2.0, sd: 0.8 } } },
				{ faceId: "f4", owner: { personId: "p4" }, attributes: { age: { tier2: true, est: 55.0, sd: 4.0 } } },
			],
		},
	};
	const singleAgeHint = detectDatedPhotoAgeHint(singleAge, cards);
	assert.equal(singleAgeHint?.kind, "person_or_date");
	assert.equal(singleAgeHint?.personName, "Elise");
	assert.equal(singleAgeHint?.text, "Elise would be 19 here, looks ~2 — wrong person or wrong date?");

	// 3. Normal ages -> null
	const normalDetail = {
		values: { effective: { capturedAt: { local: "2009-05-15T12:00:00", precision: "datetime", source: "camera" } } },
		faces: {
			faces: [
				{ faceId: "f1", owner: { personId: "p1" }, attributes: { age: { tier2: true, est: 2.2, sd: 0.8 } } },
				{ faceId: "f4", owner: { personId: "p4" }, attributes: { age: { tier2: true, est: 39.0, sd: 3.5 } } },
				{ faceId: "fpet", kind: "animal", owner: { personId: "pet1" }, attributes: { age: { tier2: true, est: 2.0, sd: 0.5 } } },
			],
		},
	};
	assert.equal(detectDatedPhotoAgeHint(normalDetail, cards), null);

	// 4. Undated photo -> null
	const undatedDetail = {
		values: { capturedAt: null, capturedAtPrecision: "unknown" },
		faces: snowDetail.faces,
	};
	assert.equal(detectDatedPhotoAgeHint(undatedDetail, cards), null);
});

test("face-view renders ages under In this photo, age on reassign button, active face note, and warm-amber mismatch callout", async () => {
	const body = installDocument();
	globalThis.matchMedia = () => ({ matches: true });
	globalThis.cancelAnimationFrame = () => {};
	globalThis.requestAnimationFrame = (cb) => { cb(0); return 1; };
	globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
	globalThis.Image = class {
		set src(value) {
			this.naturalWidth = 1000;
			this.naturalHeight = 800;
			setImmediate(() => this.onload?.());
		}
	};

	const { openFaceView } = await import("../../apps/web/src/people/face-view.mjs");

	const persons = new Map([
		["p_einar", { id: "p_einar", name: "Einar Yngve Aarflot", shortName: "Einar", born: "1970-01-15" }],
		["p_elise", { id: "p_elise", name: "Elise Aarflot", shortName: "Elise", born: "2007-07-22" }],
		["p_magne", { id: "p_magne", name: "Magne Aarflot Jr", shortName: "Magne", born: "2005-03-10" }],
		["p_future", { id: "p_future", name: "Unborn Sibling", shortName: "Unborn", born: "2009-09-01" }],
	]);

	// Case 1: Normal 2008-06-25 photo with Einar (38 -> born 1970-07-15 gives 37!), Elise (11 mo), suggested Magne (3), Tier 2 active face ~11 mo
	persons.set("p_einar", { id: "p_einar", name: "Einar Yngve Aarflot", shortName: "Einar", born: "1970-07-15" });
	let currentResponse = {
		capturedAt: "2008-06-25T11:21:00",
		capturedAtPrecision: "datetime",
		quarterTurns: 0,
		people: [{ personId: "p_einar" }, { personId: "p_elise" }, { personId: "p_future" }],
		faces: [
			{
				faceId: "f1",
				number: 1,
				box: [0.3, 0.5, 0.2, 0.2],
				owner: { personId: "p_elise", by: "auto" },
				suggestion: { personId: "p_magne", score: 0.6 },
				attributes: { age: { tier2: true, est: 0.9, sd: 0.4 } },
			},
			{
				faceId: "f2",
				number: 2,
				box: [0.7, 0.5, 0.2, 0.2],
				owner: { personId: "p_elise", by: "auto" },
				attributes: { age: { tier2: true, est: 2.0, sd: 0.7 } },
			},
		],
	};

	const env = {
		people: {
			facesOfItem: async () => currentResponse,
			cropUrl: (id) => `/crop/${id}`,
		},
		index: persons,
		context: {
			engine: {
				items: {
					thumbnailUrl: (id) => `/thumb/${id}`,
					displayUrl: (id) => `/display/${id}`,
				},
			},
		},
	};

	const h1 = openFaceView({ env, faceId: "f1", minnexItemId: "item-ok", ids: ["f1"] });
	await settle();

	const inPhotoText = body.querySelector("[data-fv-inphoto]").textContent;
	assert.match(inPhotoText, /Einar Yngve Aarflot \(37\)/);
	assert.match(inPhotoText, /Elise Aarflot \(11 mo\)/);
	assert.match(inPhotoText, /Unborn Sibling \(not born yet\)/);
	assert.ok(body.querySelector("[data-fv-inphoto] .pp-fv-age.warn"), "impossible age in photo uses warm amber .warn class");

	const reassignBtn = body.querySelector('[data-act="reassign"]');
	assert.equal(reassignBtn.textContent, "Assign to Magne Aarflot Jr (3)");

	const noteEl = body.querySelector('[data-testid="fv-age-note"]');
	assert.ok(noteEl, "quiet muted line renders for matching Tier 2 face");
	assert.equal(noteEl.textContent, "Elise was 11 mo · face looks ~11 mo");
	assert.equal(body.querySelector('[data-testid="fv-age-mismatch"]'), null);
	h1.close();

	// Case 2: 2026-12-20 photo where Elise would be 19 but face looks ~2 -> warm-amber mismatch callout
	currentResponse = {
		capturedAt: "2026-12-20T14:00:00",
		capturedAtPrecision: "datetime",
		quarterTurns: 0,
		people: [{ personId: "p_elise" }],
		faces: [
			{
				faceId: "f_bad",
				number: 1,
				box: [0.4, 0.5, 0.2, 0.2],
				owner: { personId: "p_elise", by: "auto" },
				attributes: { age: { tier2: true, est: 2.0, sd: 0.7 } },
			},
		],
	};
	const h2 = openFaceView({ env, faceId: "f_bad", minnexItemId: "item-bad", ids: ["f_bad"] });
	await settle();
	const warnEl = body.querySelector('[data-testid="fv-age-mismatch"]');
	assert.ok(warnEl, "warm-amber callout badge renders on large age mismatch");
	assert.equal(warnEl.textContent, "Would be 19 · face looks ~2 — check person or date");
	assert.equal(body.querySelector('[data-testid="fv-age-note"]'), null);
	h2.close();

	// Case 3: Review subject not born yet in Jul 2007 -> warm-amber callout even without Tier 2 estimate
	currentResponse = {
		capturedAt: "2007-07-01T10:00:00",
		capturedAtPrecision: "datetime",
		quarterTurns: 0,
		people: [],
		faces: [
			{ faceId: "f_unborn", number: 1, box: [0.5, 0.5, 0.2, 0.2], owner: null, suggestion: { personId: "p_future", score: 0.6 } },
		],
	};
	const h3 = openFaceView({
		env,
		faceId: "f_unborn",
		minnexItemId: "item-unborn",
		ids: ["f_unborn"],
		review: { personId: "p_future", personName: "Unborn" },
	});
	await settle();
	assert.equal(body.querySelector('[data-testid="fv-age-mismatch"]').textContent, "Not born yet in Jul 2007");
	h3.close();
});

test("Photo Details renders ages beside names, dated multi-person wrong-date hint with Guide with age action, and single-person note while preserving undated hint", async () => {
	// 1. Direct row rendering tests
	const pplHtml = peopleRows(
		[
			{ personId: "p1", name: "Elise Aarflot", born: "2007-07-22" },
			{ personId: "p2", name: "Unborn Kid", born: "2028-01-01" },
		],
		0,
		{
			canOpenPerson: true,
			canName: true,
			faceCount: 2,
			capturedAt: "2026-12-20T14:00:00",
			ageHint: { kind: "person_or_date", text: "Elise would be 19 here, looks ~2 — wrong person or wrong date?" },
		},
	);
	assert.match(pplHtml, /pv-person-age">\(19\)<\/span>/);
	assert.match(pplHtml, /pv-person-age warn">\(not born yet\)<\/span>/);
	assert.match(pplHtml, /data-testid="people-age-hint"/);
	assert.match(plain(pplHtml), /Elise would be 19 here, looks ~2 — wrong person or wrong date\?/);

	const taken = takenOf({ values: { effective: { capturedAt: { local: "2026-12-20T14:00:00", precision: "datetime", source: "file_date" } } } }, {});
	const srcHtml = takenSource(taken, {
		fileName: () => "",
		several: false,
		canonicalId: null,
		sourceKey: null,
		putBackId: null,
		canFindTime: false,
		datedHint: {
			kind: "likely_wrong_date",
			impliedYear: 2009,
			text: "Date may be off — looks like ~2009 (Elise, Ådne & Ingeborg ~2 yrs)",
		},
	});
	assert.match(srcHtml, /data-testid="taken-date-mismatch"/);
	assert.match(srcHtml, /data-act="ageguide"/);
	assert.match(srcHtml, /data-testid="taken-age-guide"/);
	assert.match(plain(srcHtml), /Date may be off — looks like ~2009 \(Elise, Ådne & Ingeborg ~2 yrs\)Guide with age/);

	// Undated hint stays unchanged
	const undated = takenOf({ values: { capturedAt: null, capturedAtPrecision: "unknown" } }, {});
	const undatedDetail = {
		values: { capturedAt: null, capturedAtPrecision: "unknown" },
		faces: { faces: [{ owner: { personId: "p1" }, attributes: { age: { tier2: true, est: 5.0, sd: 1.0 } } }] },
	};
	const cards = new Map([["p1", { id: "p1", name: "Elise Aarflot", shortName: "Elise", born: "2007-07-22" }]]);
	const uHint = undatedAgeHint(undatedDetail, cards);
	assert.equal(uHint.year, 2013);
	assert.match(takenSource(undated, { undatedHint: uHint, canTidyScans: true }), /data-testid="taken-age-hint"/);

	// 2. End-to-end details.mjs wiring: dated 3-toddler photo triggers Change date form on click
	const body = installDocument();
	globalThis.window = { addEventListener() {}, removeEventListener() {} };
	const { createDetails } = await import("../../apps/web/src/photo/details.mjs");

	globalThis.fetch = async (url, options = {}) => {
		const path = String(url).replace("/api/app", "");
		const method = options.method ?? "GET";
		if (path.startsWith("/events")) return new Promise(() => {});
		const okJson = (data) => ({ ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => data });
		if (method === "POST" && path === "/people/cards") {
			return okJson({
				people: [
					{ id: "p1", name: "Elise Aarflot", shortName: "Elise", born: "2007-02-15" },
					{ id: "p2", name: "Ådne Aarflot", shortName: "Ådne", born: "2007-03-10" },
					{ id: "p3", name: "Ingeborg Holm", shortName: "Ingeborg", born: "2007-04-05" },
				],
			});
		}
		if (path.startsWith("/minnex-items/m_snow")) {
			return okJson({
				minnexItem: {
					state: "active",
					listing: { minnexItemId: "m_snow" },
					values: { effective: { capturedAt: { local: "2026-12-20T14:00:00", precision: "datetime", source: "file_date" } } },
					faces: {
						people: [{ personId: "p1" }, { personId: "p2" }, { personId: "p3" }],
						faces: [
							{ faceId: "f1", owner: { personId: "p1" }, attributes: { age: { tier2: true, est: 2.0, sd: 0.7 } } },
							{ faceId: "f2", owner: { personId: "p2" }, attributes: { age: { tier2: true, est: 2.1, sd: 0.8 } } },
							{ faceId: "f3", owner: { personId: "p3" }, attributes: { age: { tier2: true, est: 1.9, sd: 0.7 } } },
						],
						unnamed: [],
					},
					history: [],
					historyTotal: 0,
					fileCopies: [],
				},
			});
		}
		return okJson({});
	};

	const aside = document.createElement("aside");
	const caption = document.createElement("div");
	body.replaceChildren(aside, caption);
	const details = createDetails(aside, {
		caption,
		hooks: { onPerson() {}, onNameFaces() {} },
		veiled: () => false,
		close() {},
		follow() {},
		changed() {},
		detailChanged() {},
		isStackTile: () => false,
		stackCount: () => 0,
		layout: () => ({ order: [], hidden: [], start: "open" }),
	});
	await details.show("m_snow", {});
	assert.ok(aside.querySelector('[data-testid="taken-date-mismatch"]'), "dated multi-person wrong-date warning renders in Taken row");
	assert.equal(aside.querySelector('[data-testid="people-age-hint"]'), null, "multi-person wrong-date hint does not duplicate in People row");
	assert.match(aside.innerHTML, /Elise Aarflot<\/button> <span class="pv-person-age">\(19\)<\/span>/);

	// Warning banner points directly to Guide with age (no duplicate above it), while Change in header opens Taken edit form!
	const warnGuideBtn = aside.querySelector('[data-testid="taken-date-mismatch"] [data-act="ageguide"]');
	assert.ok(warnGuideBtn, "wrong-date warning banner includes Guide with age button");
	assert.equal(aside.querySelectorAll('[data-testid="taken-age-guide"]').length, 1, "no duplicate Guide with age button when warning banner is shown");
	const changeBtn = aside.querySelector('.pv-taken-head [data-act="edit"][data-arg="taken"]');
	assert.ok(changeBtn);
	await click(changeBtn);
	assert.ok(aside.querySelector('form[data-form="taken"]'), "clicking Change in Taken header opens the existing Taken edit form");
	details.destroy();
});

test("faceAgeBadge, faceTitle, and Person -> Faces Worth checking render crisp age badges and clear tooltips", async () => {
	const elise = { id: "p_elise", name: "Elise Aarflot", shortName: "Elise", born: "2007-07-22", died: null };

	// Server ageCheck: before_birth
	const b1 = faceAgeBadge({ capturedAt: "2007-02-15", ageCheck: { reason: "before_birth", expectedAge: -0.43 } }, elise);
	assert.deepEqual(b1, {
		reason: "before_birth",
		label: "Not born yet",
		tooltip: "Elise wasn't born yet in Feb 2007 — check person or photo date",
	});

	// Server ageCheck: age_mismatch
	const b2 = faceAgeBadge({ capturedAt: "2026-12-20", ageCheck: { reason: "age_mismatch", expectedAge: 19.4, estimatedAge: 2.1, estimatedSd: 0.8 } }, elise);
	assert.equal(b2.label, "Age 19 · looks ~2");
	assert.equal(b2.tooltip, "Elise would be 19 here, looks ~2 — check person or photo date");

	// Client-side detection from capturedAt + person.died
	const elder = { id: "p_elder", name: "Olav Holm", shortName: "Olav", born: "1930-01-01", died: "2015-03-10" };
	const b3 = faceAgeBadge({ capturedAt: "2017-08-01" }, elder);
	assert.equal(b3.label, "After death");
	assert.equal(b3.tooltip, "Photo dated Aug 2017, after Olav passed away — check person or photo date");

	// faceTitle appends clear age tooltip reason
	const titleWithAge = faceTitle(
		{ likeness: 0.35, by: "auto", capturedAt: "2007-07-01", ageCheck: { reason: "before_birth", expectedAge: -0.5 } },
		{ first: "Elise" },
	);
	assert.match(titleWithAge, /Elise wasn't born yet in Jul 2007 — check person or photo date/);

	// Person -> Faces Worth checking DOM test
	const body = installDocument();
	globalThis.requestAnimationFrame = (step) => setImmediate(step);
	const { createFacesTab } = await import("../../apps/web/src/people/person-faces.mjs");

	const lookTiles = [
		{ faceId: "l_before", minnexItemId: "m1", twins: [], likeness: 0.32, by: "auto", band: "look", capturedAt: "2007-02-15", ageCheck: { reason: "before_birth", expectedAge: -0.43 } },
		{ faceId: "l_mismatch", minnexItemId: "m2", twins: [], likeness: 0.34, by: "auto", band: "look", capturedAt: "2026-12-20", age: { tier2: true, est: 2.1, sd: 0.8 } },
		{ faceId: "l_ok", minnexItemId: "m3", twins: [], likeness: 0.36, by: "auto", band: "look", capturedAt: "2009-08-01", age: { tier2: true, est: 2.1, sd: 0.8 } },
	];
	const env = {
		people: {
			status: async () => ({ loaded: true }),
			suggestions: async () => ({ tiles: [], tileCount: 0, page: { offset: 0, limit: 200, total: 0 } }),
			facesByBand: async () => ({
				bands: { look: lookTiles.length, maybe: 0, auto: 0, sure: 0 },
				lists: {
					look: { tiles: lookTiles, total: lookTiles.length },
					maybe: { tiles: [], total: 0 },
					auto: { tiles: [], total: 0 },
					sure: { tiles: [], total: 0 },
				},
			}),
			candidates: async () => ({ candidates: [] }),
		},
		pets: {},
		index: { get: () => null, firstNames: () => new Map(), search: () => [], hasName: () => false, load() {} },
		pictures: { faceImage: (id) => `<img src="/crop/${id}" alt="">`, avatar: () => "" },
		say() {},
		go() {},
	};
	const shared = {
		env,
		id: "p_elise",
		kind: "person",
		person: { ...elise, faceCounts: { suggestedFaces: 0 } },
		first: () => "Elise",
		reload: async () => {},
		write() {},
	};
	const tab = createFacesTab(shared);
	tab.el.clientWidth = 1280;
	body.replaceChildren(tab.el);
	tab.render();
	await settle(30);

	const beforeBadge = tab.el.querySelector('[data-lfw="l_before"] [data-testid="look-age-badge"]');
	assert.ok(beforeBadge, "server-flagged before_birth tile shows compact age badge");
	assert.equal(beforeBadge.textContent, "Not born yet");
	assert.equal(beforeBadge.getAttribute("title"), "Elise wasn't born yet in Feb 2007 — check person or photo date");

	const mismatchBadge = tab.el.querySelector('[data-lfw="l_mismatch"] [data-testid="look-age-badge"]');
	assert.ok(mismatchBadge, "client-detected age_mismatch tile shows compact age badge");
	assert.equal(mismatchBadge.textContent, "Age 19 · looks ~2");
	assert.equal(mismatchBadge.getAttribute("title"), "Elise would be 19 here, looks ~2 — check person or photo date");

	const okBadge = tab.el.querySelector('[data-lfw="l_ok"] [data-testid="look-age-badge"]');
	assert.equal(okBadge, null, "consistent age tile renders zero age badge clutter");
	tab.destroy?.();
});
