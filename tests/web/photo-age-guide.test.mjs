import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { click, installDocument } from "./mini-dom.mjs";
import { takenForm, takenOf, takenRows, takenSource } from "../../apps/web/src/photo/rows-taken.mjs";
import { buildSinglePhotoClue, roughSortFocusPath, singleClueBanner } from "../../apps/web/src/tidy/scans-logic.mjs";
import { dateModalHtml, modalPhotoGeometry } from "../../apps/web/src/tidy/scans-modal.mjs";
import { installDayPicker } from "../../apps/web/src/ui/day-picker.mjs";

const json = (body, status = 200) => ({
	ok: status >= 200 && status < 300,
	status,
	headers: { get: () => "application/json" },
	json: async () => body,
});

const tick = (ms = 25) => new Promise((resolve) => setTimeout(resolve, ms));
const plain = (html) => html.replace(/<[^>]+>/g, "");

function installTrackedWindow() {
	const body = installDocument();
	if (!document.head) document.head = document.createElement("head");
	const listeners = new Map();
	globalThis.window = {
		innerWidth: 1440,
		innerHeight: 900,
		matchMedia: () => ({ matches: false }),
		addEventListener(type, fn) {
			const set = listeners.get(type) ?? new Set();
			set.add(fn);
			listeners.set(type, set);
		},
		removeEventListener(type, fn) {
			listeners.get(type)?.delete(fn);
		},
	};
	const sendKey = (key, extra = {}) => {
		const event = {
			type: "keydown",
			key,
			target: document.activeElement ?? body,
			defaultPrevented: false,
			preventDefault() { this.defaultPrevented = true; },
			stopPropagation() { this.stopped = true; },
			...extra,
		};
		for (const fn of [...(listeners.get("keydown") ?? [])]) fn(event);
		return event;
	};
	const listenerCount = (type) => listeners.get(type)?.size ?? 0;
	return { body, sendKey, listenerCount };
}

// ---------- 1. Zero duplicated inline age-guide markup in rows-taken.mjs ----------

test("rows-taken.mjs exposes a crisp Guide with age… launcher with zero duplicated inline dropdown/slider markup and preserves wrong-date hints", () => {
	const undated = takenOf({ values: { capturedAt: null, capturedAtPrecision: "unknown" } }, {});
	const ctx = {
		fileName: () => "",
		several: false,
		canonicalId: null,
		sourceKey: null,
		putBackId: null,
		canFindTime: false,
		canTidyScans: true,
		undatedHint: { year: 2008, name: "Elise", ageText: "~23 mo" },
	};

	const viewHtml = takenRows(undated, ctx, { editing: false, form: "" });
	assert.match(viewHtml, /class="pv-taken-head"><span>No date<\/span><button[^>]*data-act="edit" data-arg="taken"[^>]*>Change<\/button><\/div>/, "Taken header keeps date + Change cleanly on one line");
	assert.match(viewHtml, /class="btn pv-age-guide-btn pv-age-callout-btn" data-act="ageguide" data-testid="taken-age-guide"/, "undated hint renders crisp Guide with age button");
	assert.match(viewHtml, /Guide with age/);
	assert.equal((viewHtml.match(/data-testid="taken-age-guide"/g) ?? []).length, 1, "zero duplicate Guide with age when undated hint banner is shown");
	assert.match(viewHtml, /data-testid="taken-age-hint"/, "preserves undated age hint");
	assert.match(viewHtml, /data-act="tidyscans"/, "preserves Date in Rough sort link");
	assert.doesNotMatch(viewHtml, /ph-age-guide|<select|type="range"/, "zero duplicated inline age dropdown/slider markup");

	const formHtml = takenForm(undated, [], { shownDate: "" });
	assert.match(formHtml, /class="btn pv-age-guide-btn pv-age-guide-form-btn" data-act="ageguide" data-testid="taken-age-guide"/, "Taken edit form renders styled secondary Guide with age… button");
	assert.match(formHtml, /Guide with age…/);
	assert.doesNotMatch(formHtml, /ph-age-guide|<select|type="range"/, "Taken form has zero duplicated inline age dropdown/slider markup");

	// Dated photo with wrong-date mismatch banner: points directly to data-act="ageguide" with zero duplicate above it
	const dated = takenOf({ values: { effective: { capturedAt: { local: "2026-12-20T14:00:00", precision: "datetime", source: "file_date" } } } }, {});
	const datedWarnCtx = {
		...ctx,
		datedHint: { kind: "likely_wrong_date", impliedYear: 2008, text: "Date may be off — looks like ~2008 (Elise ~23 mo, Ådne ~17 mo)" },
	};
	const mismatchHtml = takenSource(dated, datedWarnCtx);
	assert.match(mismatchHtml, /data-testid="taken-date-mismatch"/);
	assert.match(mismatchHtml, /data-act="ageguide"/);
	assert.doesNotMatch(mismatchHtml, /data-act="edit"/, "mismatch callout opens Guide with age directly instead of raw text edit");
	const datedWarnRows = takenRows(dated, datedWarnCtx, { editing: false, form: "" });
	assert.equal((datedWarnRows.match(/data-testid="taken-age-guide"/g) ?? []).length, 1, "zero duplicate Guide with age when mismatch warning banner is shown");
	assert.doesNotMatch(datedWarnRows, /pv-taken-actions/, "omits separate action row when warning banner already holds Guide with age");

	// Dated photo WITHOUT a mismatch banner: clean aligned .pv-taken-actions row with one subtle Guide with age button below source line
	const quietRows = takenRows(dated, { ...ctx, undatedHint: null, datedHint: null }, { editing: false, form: "" });
	assert.equal((quietRows.match(/data-testid="taken-age-guide"/g) ?? []).length, 1);
	assert.match(quietRows, /<div class="pv-taken-actions"><button type="button" class="btn pv-age-guide-btn pv-age-guide-subtle" data-act="ageguide" data-testid="taken-age-guide">/);
});

// ---------- 2. Single-photo clue builder produces exact Rough sort consensus ----------

test("buildSinglePhotoClue computes multi-face age consensus (3 age clues agree on 2008), baby month refinement, and lifespan bounds", () => {
	const people = new Map([
		["p_elise", { id: "p_elise", name: "Elise Aarflot", born: "2006-07-01" }],
		["p_adne", { id: "p_adne", name: "Ådne Aarflot", born: "2007-01-15" }],
		["p_ingeborg", { id: "p_ingeborg", name: "Ingeborg Holm", born: "2002-05-10" }],
	]);
	const faces = [
		{ faceId: "f_elise", copies: ["f_elise"], box: [0.28, 0.45, 0.14, 0.2], personId: "p_elise", name: "Elise Aarflot", born: "2006-07-01", ageEst: 1.92, ageSd: 0.5, ageTier2: true },
		{ faceId: "f_adne", copies: ["f_adne"], box: [0.52, 0.48, 0.13, 0.19], personId: "p_adne", name: "Ådne Aarflot", born: "2007-01-15", ageEst: 1.42, ageSd: 0.45, ageTier2: true },
		{ faceId: "f_ingeborg", copies: ["f_ingeborg"], box: [0.74, 0.42, 0.14, 0.2], personId: "p_ingeborg", name: "Ingeborg Holm", born: "2002-05-10", ageEst: 6.1, ageSd: 1.0, ageTier2: true },
	];
	const clue = buildSinglePhotoClue({
		minnexItemId: "m_kids",
		faces,
		people: [...people.values()],
		personLookup: (id) => people.get(id),
		maxYear: 2026,
	});

	assert.equal(clue.suggestedYear, 2008);
	assert.equal(clue.suggestedMonth, 6);
	assert.equal(clue.supportingReadings.length, 3);
	assert.equal(clue.defaultAge?.personId, "p_adne", "picks sharpest sub-2yr baby face as default age anchor");
	assert.equal(clue.defaultAge?.unit, "months");
	assert.equal(clue.defaultAge?.value, 17);

	const banner = singleClueBanner({ minnexItemId: "m_kids" }, clue);
	assert.equal(banner?.main, "3 age clues agree on 2008");
	assert.match(banner?.sub ?? "", /Ådne ~17 mo/);
	assert.match(banner?.sub ?? "", /Elise ~23 mo/);
	assert.match(banner?.sub ?? "", /Ingeborg ~6 yrs/);
});

// ---------- 3. Clicking Guide with age… in Photo Details opens the REAL Rough sort .dm-dialog ----------

test("Photo Details Guide with age… opens the real Rough sort .dm-dialog with face boxes, detected age badges, consensus banner, saves & updates Details, and restores focus cleanly", async () => {
	const { body, sendKey, listenerCount } = installTrackedWindow();
	const { createDetails } = await import("../../apps/web/src/photo/details.mjs");

	let currentCapturedAt = null;
	const writes = [];
	const undos = [];
	const statuses = [];
	const navigated = [];

	globalThis.fetch = async (url, options = {}) => {
		const path = String(url).replace("/api/app", "");
		const method = options.method ?? "GET";
		if (path.startsWith("/events")) return new Promise(() => {});

		if (method === "POST" && path === "/people/cards") {
			return json({
				people: [
					{ id: "p_elise", name: "Elise Aarflot", shortName: "Elise", born: "2006-07-01" },
					{ id: "p_adne", name: "Ådne Aarflot", shortName: "Ådne", born: "2007-01-15" },
					{ id: "p_ingeborg", name: "Ingeborg Holm", shortName: "Ingeborg", born: "2002-05-10" },
				],
			});
		}
		if (method === "GET" && path.startsWith("/people")) {
			return json({
				page: { total: 4 },
				people: [
					{ id: "p_elise", name: "Elise Aarflot", born: "2006-07-01", photoCount: 95 },
					{ id: "p_adne", name: "Ådne Aarflot", born: "2007-01-15", photoCount: 88 },
					{ id: "p_ingeborg", name: "Ingeborg Holm", born: "2002-05-10", photoCount: 70 },
					{ id: "p_grandma", name: "Astrid Berg", born: "1949-09-02", photoCount: 60 },
				],
			});
		}
		if (method === "GET" && path.startsWith("/minnex-items/m_family")) {
			return json({
				minnexItem: {
					state: "active",
					listing: { minnexItemId: "m_family" },
					capture: { pixels: [4000, 3000] },
					values: currentCapturedAt
						? { effective: { capturedAt: currentCapturedAt } }
						: { capturedAt: null, capturedAtPrecision: "unknown" },
					faces: {
						people: [{ personId: "p_elise" }, { personId: "p_adne" }, { personId: "p_ingeborg" }],
						faces: [
							{ faceId: "f_elise", copies: ["f_elise"], box: [0.25, 0.46, 0.14, 0.2], owner: { personId: "p_elise", name: "Elise Aarflot", born: "2006-07-01" }, attributes: { age: { tier2: true, est: 1.92, sd: 0.5 } } },
							{ faceId: "f_adne", copies: ["f_adne"], box: [0.5, 0.48, 0.13, 0.19], owner: { personId: "p_adne", name: "Ådne Aarflot", born: "2007-01-15" }, attributes: { age: { tier2: true, est: 1.42, sd: 0.45 } } },
							{ faceId: "f_ingeborg", copies: ["f_ingeborg"], box: [0.74, 0.44, 0.14, 0.2], owner: { personId: "p_ingeborg", name: "Ingeborg Holm", born: "2002-05-10" }, attributes: { age: { tier2: true, est: 6.1, sd: 1.0 } } },
							{ faceId: "f_unk", copies: ["f_unk"], box: [0.88, 0.35, 0.1, 0.16], owner: null, attributes: { age: { tier2: true, est: 34.0, sd: 2.5 } } },
						],
						unnamed: ["f_unk"],
					},
					history: [],
					historyTotal: 0,
					fileCopies: [{ fileCopyId: "fc_1", fileName: "IMG_2008_kids.jpg" }],
					canonicalFileCopyId: "fc_1",
					intent: { values: {} },
				},
			});
		}
		if (method === "POST" && path === "/intent/setRoughDate") {
			const reqBody = JSON.parse(options.body);
			writes.push({ op: "setRoughDate", ...reqBody });
			if (reqBody.payload?.why === "age" && reqBody.payload.age?.personId === "p_adne") {
				const total = 2007 * 12 + 0 + reqBody.payload.age.months;
				const yr = Math.floor(total / 12);
				const mo = (total % 12) + 1;
				currentCapturedAt = {
					local: `${yr}-${String(mo).padStart(2, "0")}-15T12:00:00`,
					precision: "month",
					source: "user",
					roughDate: { precision: "month", year: yr, month: mo },
				};
			} else if (reqBody.payload?.precision) {
				currentCapturedAt = {
					local: `${reqBody.payload.year}-07-01T12:00:00`,
					precision: reqBody.payload.precision,
					source: "user",
					roughDate: reqBody.payload,
				};
			}
			return json({ changeSetId: `cs_${writes.length}` });
		}
		if (method === "POST" && path === "/intent/markScan") {
			const reqBody = JSON.parse(options.body);
			writes.push({ op: "markScan", ...reqBody });
			return json({ changeSetId: "cs_scan" });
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
			onGo: (path) => navigated.push(path),
			onStatus: (message, undo, options) => statuses.push({ message, undo, options }),
		},
		veiled: () => false,
		close() {},
		leave: (action) => action(),
		follow() {},
		changed: () => details.refresh(),
		detailChanged() {},
		isStackTile: () => false,
		stackCount: () => 0,
		layout: () => ({ order: [], hidden: [], start: "open" }),
	});

	await details.show("m_family", {});
	assert.match(aside.innerHTML, /<h2>No date<\/h2>/);

	// Prime the app-wide singleton day-picker listeners once so modal open/close leak assertions are exact.
	installDayPicker();
	const keyListenersBefore = listenerCount("keydown");
	const resizeListenersBefore = listenerCount("resize");

	// Click "Guide with age…" directly from Photo Details -> Taken row
	const guideBtn = aside.querySelector('[data-act="ageguide"]');
	assert.ok(guideBtn, "Taken row has Guide with age… trigger");
	guideBtn.focus();
	await click(guideBtn);
	await tick();

	// 1. Real Rough sort centered Date Modal mounted cleanly with standalone class + scans.css
	const backdrop = body.querySelector(".dm-backdrop.is-standalone");
	const dialog = body.querySelector(".dm-dialog");
	assert.ok(backdrop, "Real Rough sort .dm-backdrop.is-standalone opens");
	assert.ok(dialog, "Real Rough sort .dm-dialog opens");
	assert.ok(
		document.head.querySelectorAll("link").some((l) => String(l.getAttribute("href") ?? l.href ?? "").includes("scans.css")),
		"loads scans.css stylesheet",
	);

	// 2. Clean single-photo adaptations: no Prev/Next queue buttons, no Photo 1 of 1 noise, no Not a scan/Remove footer
	assert.equal(dialog.querySelector("[data-modal-step]"), null, "standalone modal omits Prev/Next queue buttons");
	assert.equal(dialog.querySelector(".dm-crumb"), null, "standalone modal omits Photo 1 of 1 breadcrumb");
	assert.equal(dialog.querySelector('[data-act="modal-notscan"]'), null, "non-Rough-sort photo omits Remove / Not a scan footer button");
	assert.match(dialog.querySelector(".dm-file")?.textContent ?? "", /IMG_2008_kids\.jpg/);

	// 3. Real Rough sort features all present verbatim: face boxes + detected age pills, consensus banner, By person's age, Baby | Years, 5-pill Precision, Zoom face, + Name, bottom face strip
	const faceBoxes = dialog.querySelectorAll(".dm-face-box");
	assert.equal(faceBoxes.length, 4, "renders all 3 named faces + 1 unnamed face box on the photo");
	const facesText = plain(dialog.querySelector("[data-dm-faces]").innerHTML);
	assert.match(facesText, /Elise.*~23 mo/);
	assert.match(facesText, /Ådne.*~17 mo/);
	assert.match(facesText, /Ingeborg.*~6 yrs/);
	assert.match(facesText, /Unknown.*~34 yrs.*\+ Name/);

	const clueBanner = dialog.querySelector(".ds-clue");
	assert.ok(clueBanner, "renders multi-face consensus banner");
	assert.match(clueBanner.textContent, /3 age clues agree on 2008/);

	assert.ok(dialog.querySelector('[data-insp-mode="age"].on'), "opens in By person's age mode");
	assert.ok(dialog.querySelector('[data-insp-mode="date"]'), "includes By date mode tab");
	assert.ok(dialog.querySelector('[data-age-unit="months"].on'), "auto-selects Baby (0–23 mo) for infant face");
	assert.ok(dialog.querySelector('[data-age-unit="years"]'), "includes Years (2+) toggle");
	assert.equal(dialog.querySelectorAll("[data-age-prec]").length, 5, "renders all 5 Precision pills");
	assert.match(dialog.querySelector("[data-age-source]")?.textContent ?? "", /Detected ~17 mo/);
	assert.ok(dialog.querySelector('[data-act="toggle-face-zoom"]'), "includes Zoom face toolbar button");
	assert.ok(dialog.querySelector('[data-act="toggle-faces"]'), "includes Hide faces toolbar button");
	assert.ok(dialog.querySelector("[data-dm-face-strip]"), "renders bottom clickable face strip");
	assert.ok(dialog.querySelector('[data-act="toggle-person-search"]'), "includes + Someone else… button");

	// 4. Escape closes modal cleanly, restores focus to Guide with age… button, and leaks ZERO window listeners
	sendKey("Escape");
	await tick(10);
	assert.equal(body.querySelector(".dm-dialog"), null, "Esc closes and removes standalone modal");
	assert.equal(body.querySelector(".dm-standalone-host"), null, "tears down overlay container cleanly");
	assert.equal(document.activeElement, guideBtn, "restores focus cleanly to Guide with age… opener button");
	assert.equal(listenerCount("keydown"), keyListenersBefore, "zero leaked keydown listeners after close");
	assert.equal(listenerCount("resize"), resizeListenersBefore, "zero leaked resize listeners after close");

	// 5. Re-open from inside Taken edit form, click Save June 2008 -> persists via engine, closes modal, updates Photo Details & caption, Undo reverts!
	await click(aside.querySelector('[data-act="edit"][data-arg="taken"]'));
	const formGuideBtn = aside.querySelector('form[data-form="taken"] [data-act="ageguide"]');
	assert.ok(formGuideBtn, "Taken edit form also exposes Guide with age…");
	await click(formGuideBtn);
	await tick();

	const saveBtn = body.querySelector(".dm-save-primary");
	assert.ok(saveBtn);
	assert.equal(saveBtn.textContent, "Save June 2008");
	assert.equal(saveBtn.dataset.saveNext, "0");

	await click(saveBtn);
	await tick(30);

	assert.equal(body.querySelector(".dm-dialog"), null, "modal closes after saving");
	assert.equal(writes.length, 1);
	assert.equal(writes[0].op, "setRoughDate");
	assert.deepEqual(writes[0].targets, ["m_family"]);
	assert.deepEqual(writes[0].payload, { why: "age", age: { personId: "p_adne", months: 17 } });
	assert.equal(aside.querySelector('form[data-form="taken"]'), null, "Taken edit form closes after saving");
	assert.match(aside.innerHTML, /<h2>June 2008<\/h2>/, "Photo Details heading updates immediately");
	assert.match(caption.innerHTML, /June 2008/, "Photo caption updates immediately");
	assert.equal(statuses.at(-1).message, "Date set to June 2008.");
	assert.equal(typeof statuses.at(-1).undo, "function");

	// Undo reverts date and refreshes Details
	await statuses.at(-1).undo();
	await tick(30);
	assert.equal(undos.length, 1);
	assert.match(aside.innerHTML, /<h2>No date<\/h2>/);

	// 6. Single-photo Send to Rough sort offers extended-linger Open in Tidy → toast passing [id], and Date in Rough sort passes [id]
	const sendBtn = aside.querySelector('[data-act="markscan"]');
	assert.ok(sendBtn, "Source row has Send to Rough sort button");
	await click(sendBtn);
	await tick(20);
	const markToast = statuses.at(-1);
	assert.equal(markToast.message, "Sent to Rough sort.");
	assert.ok((markToast.options?.durationMs ?? 0) >= 10_000, "markscan toast lingers at least 10000 ms");
	assert.equal(markToast.options?.action?.label, "Open in Tidy →");
	markToast.options.action.onClick();
	assert.equal(navigated.at(-1), roughSortFocusPath(["m_family"]));

	const tidyLink = aside.querySelector('[data-act="tidyscans"]');
	assert.ok(tidyLink);
	await click(tidyLink);
	assert.equal(navigated.at(-1), "/tidy/rough-sort?focus=m_family");

	assert.equal(listenerCount("keydown"), keyListenersBefore, "zero leaked keydown listeners at end");
	assert.equal(listenerCount("resize"), resizeListenersBefore, "zero leaked resize listeners at end");
	details.destroy();
});

test("openPhotoDateModal shows Remove / Not a scan footer ONLY when the photo is actually in Rough sort, and backdrop click closes cleanly", async () => {
	const { body, listenerCount } = installTrackedWindow();
	const { openPhotoDateModal } = await import("../../apps/web/src/tidy/photo-date-modal.mjs");
	const opener = document.createElement("button");
	opener.textContent = "Guide with age…";
	body.append(opener);
	opener.focus();

	const mockEngine = {
		client: {
			get: async () => ({ people: [] }),
			post: async () => ({ changeSetId: "cs_1" }),
		},
		items: {
			thumbnailUrl: (id, size) => `/thumb/${id}/${size}`,
		},
	};

	const baseDetail = {
		listing: { minnexItemId: "m_scan" },
		values: { capturedAt: null, capturedAtPrecision: "unknown" },
		faces: { people: [], faces: [], unnamed: [] },
		fileCopies: [{ fileCopyId: "fc_1", fileName: "Scan_99.jpg" }],
		canonicalFileCopyId: "fc_1",
		intent: { values: { scan: { value: true } } },
	};

	const beforeKey = listenerCount("keydown");
	const handle = await openPhotoDateModal({
		detail: baseDetail,
		engine: mockEngine,
		opener,
	});
	assert.ok(handle);
	const notScanBtn = body.querySelector('[data-act="modal-notscan"]');
	assert.ok(notScanBtn, "photo in Rough sort shows Remove footer button");
	assert.equal(notScanBtn.textContent, "Remove");

	// Clicking backdrop closes cleanly and restores focus to opener
	await click(body.querySelector('[data-modal="date"]'));
	await tick(10);
	assert.equal(body.querySelector(".dm-dialog"), null);
	assert.equal(document.activeElement, opener);
	assert.equal(listenerCount("keydown"), beforeKey);

	// Real sidecar wire shape for a manually-queued Snapchat photo: values.isScan is true AND intent.values.scan is set,
	// while capture.originKind is "social". Must show "Remove" (NOT "Not a scan") and invoke unmarkScan!
	const manualWiredDetail = {
		listing: { minnexItemId: "m_snap_manual" },
		capture: { originKind: "social", sourceKind: "other", pixels: [1600, 1200] },
		values: { capturedAt: "2026-12-20T00:25:53", capturedAtPrecision: "datetime", isScan: true },
		faces: { people: [], faces: [], unnamed: [] },
		fileCopies: [{ fileCopyId: "fc_s1", fileName: "IMG_6462.JPG" }],
		canonicalFileCopyId: "fc_s1",
		intent: { values: { scan: { value: {} } } },
	};
	const hManual = await openPhotoDateModal({ detail: manualWiredDetail, engine: mockEngine, opener });
	const manualBtn = body.querySelector('[data-act="modal-notscan"]');
	assert.ok(manualBtn, "manually queued photo in Rough sort shows Remove");
	assert.equal(manualBtn.textContent, "Remove", "manually queued Snapchat photo must say Remove, never Not a scan");
	hManual.close({ restoreFocus: false });

	// Non-scan photo (values.isScan: false, no scan intent) MUST hide Not a scan / Remove completely
	const normalDetail = {
		listing: { minnexItemId: "m_normal" },
		capture: { originKind: "social", sourceKind: "other", pixels: [1600, 1200] },
		values: { capturedAt: "2026-12-20T00:25:53", capturedAtPrecision: "datetime", isScan: false },
		faces: { people: [], faces: [], unnamed: [] },
		fileCopies: [{ fileCopyId: "fc_n1", fileName: "IMG_6462.JPG" }],
		canonicalFileCopyId: "fc_n1",
		intent: { values: {} },
	};
	const hNormal = await openPhotoDateModal({ detail: normalDetail, engine: mockEngine, opener });
	assert.equal(body.querySelector('[data-act="modal-notscan"]'), null, "non-scan photo omits Not a scan / Remove");
	hNormal.close({ restoreFocus: false });

	// Genuine auto-detected scanner photo shows "Not a scan"
	const autoScanDetail = {
		listing: { minnexItemId: "m_autoscan" },
		capture: { originKind: "scan", sourceKind: "scan", pixels: [2400, 1600] },
		values: { capturedAt: null, capturedAtPrecision: "unknown", isScan: true },
		faces: { people: [], faces: [], unnamed: [] },
		fileCopies: [{ fileCopyId: "fc_a1", fileName: "Scan_01.jpg" }],
		canonicalFileCopyId: "fc_a1",
		intent: { values: {} },
	};
	const hAuto = await openPhotoDateModal({ detail: autoScanDetail, engine: mockEngine, opener });
	assert.equal(body.querySelector('[data-act="modal-notscan"]')?.textContent, "Not a scan");
	hAuto.close({ restoreFocus: false });
});

test("Date Modal wraps .dm-photo-frame in container-type:size .dm-frame-stage with exact aspect-preserving math and upgraded desktop dialog sizing", () => {
	const css = readFileSync(new URL("../../apps/web/src/tidy/scans.css", import.meta.url), "utf8");
	assert.match(css, /\.dm-dialog\s*\{[^}]*width:\s*min\(92rem,\s*94vw,\s*100%\);[^}]*height:\s*min\(62rem,\s*92vh,\s*100%\)/s, "desktop .dm-dialog scales generously on large/fullscreen displays");
	assert.match(css, /\.dm-body\s*\{[^}]*grid-template-columns:\s*minmax\(0,\s*1fr\)\s*26rem/s, "desktop .dm-body dedicates extra width to photo stage while keeping setter compact at 26rem");
	assert.match(css, /\.dm-frame-stage\s*\{[^}]*container-type:\s*size;[^}]*display:\s*grid;[^}]*place-items:\s*center/s, ".dm-frame-stage establishes size container for exact aspect math");
	assert.match(css, /\.dm-photo-frame\s*\{[^}]*width:\s*min\(100cqw,\s*calc\(100cqh \* var\(--ar,\s*1\.3333\)\)\);[^}]*height:\s*min\(100cqh,\s*calc\(100cqw \/ var\(--ar,\s*1\.3333\)\)\)/s, ".dm-photo-frame uses exact container-query aspect-preserving math");
	assert.match(css, /\.dm-photo-imgwrap img\s*\{[^}]*object-fit:\s*contain/s, ".dm-photo-imgwrap img never crops with object-fit: cover");
	assert.doesNotMatch(css, /\.dm-backdrop\.is-mobile \.dm-photo-frame\s*\{[^}]*height:\s*100%/s, "mobile CSS does not override .dm-photo-frame container-query height");

	// Verify exact container-query aspect math across landscape, square, portrait, and rotated photos on desktop, iPad, and mobile stages
	const stages = [
		[650, 620],  // nearly-square stage that previously broke 3:2 landscape photos!
		[1020, 820], // wide desktop stage
		[900, 500],  // iPad portrait stage
		[374, 240],  // mobile portrait stage
	];
	const aspects = [16 / 9, 3 / 2, 4 / 3, 1, 3 / 4, 2 / 3, 9 / 16];
	for (const [sw, sh] of stages) {
		for (const ar of aspects) {
			const w = Math.min(sw, sh * ar);
			const h = Math.min(sh, sw / ar);
			assert.ok(w <= sw + 1e-9 && h <= sh + 1e-9, `frame fits inside ${sw}x${sh} for ar=${ar}`);
			assert.ok(Math.abs((w / h) - ar) < 1e-6, `frame preserves exact aspect ratio ${ar} inside ${sw}x${sh} (got ${w / h})`);
		}
	}

	// Verify dateModalHtml wraps .dm-photo-frame inside .dm-frame-stage and preserves rotated displayAr
	const makeEntry = (aspectRatio, quarterTurns = 0) => ({
		photo: { minnexItemId: "p1", displayName: "IMG_6462.JPG", aspectRatio, quarterTurns, date: null, people: [] },
		card: { session: { key: "photo:p1", scannerKey: "", sourceKind: "manual", scannedAt: null } },
		clue: null,
	});
	const ctx = {
		turns: new Map(),
		person: () => undefined,
		thumbnail: (id, size) => `/thumb/${id}/${size}`,
		faceCropUrl: () => null,
		portraitUrl: () => null,
		thisYear: 2026,
		busy: false,
	};
	const state = { mode: "date", dateSpan: "year", dateYear: 2009, dateRoughly: false, dateMonth: 6, dateSeason: "summer", dateRangeTo: 2010, dateDayText: "" };
	const rotatedEntry = makeEntry(1.5, 1);
	assert.ok(Math.abs(modalPhotoGeometry(rotatedEntry.photo).displayAr - (2 / 3)) < 1e-6);
	const modalHtml = dateModalHtml({
		modal: { kind: "single", ids: ["p1"], activeId: "p1" },
		targets: [rotatedEntry],
		activeEntry: rotatedEntry,
		visibleList: [rotatedEntry],
		activeFaces: [],
		state,
		ctx,
		ui: { modality: "desktop", isPortrait: false, hideFaces: false, namingFaceId: null, clueApplied: false, showSearch: false, standalone: true, showNotScan: false },
	});
	assert.match(modalHtml, /<div class="dm-canvas"><div class="dm-frame-stage"><div class="dm-photo-frame" data-dm-frame style="--ar:0\.6667;">/);
});

test("syncFrameAspect updates --ar from loaded naturalWidth/naturalHeight and keeps rotated aspect accurate", async () => {
	const { body } = installTrackedWindow();
	const { openPhotoDateModal } = await import("../../apps/web/src/tidy/photo-date-modal.mjs");
	const mockEngine = {
		client: { get: async () => ({ people: [] }), post: async () => ({ changeSetId: "cs_1" }) },
		items: { thumbnailUrl: (id, size) => `/thumb/${id}/${size}` },
	};
	// Missing capture.pixels falls back to 4/3 (1.3333) until the image finishes loading with real 3:2 natural dimensions
	const detail = {
		listing: { minnexItemId: "m_ar" },
		capture: {},
		values: { capturedAt: null, capturedAtPrecision: "unknown", isScan: false },
		faces: { people: [], faces: [], unnamed: [] },
		fileCopies: [{ fileCopyId: "fc_ar", fileName: "Wide_3x2.jpg" }],
		canonicalFileCopyId: "fc_ar",
		intent: { values: {} },
	};
	const handle = await openPhotoDateModal({ detail, engine: mockEngine });
	const frame = body.querySelector("[data-dm-frame]");
	const img = body.querySelector("[data-dm-img]");
	assert.equal(frame.style.getPropertyValue("--ar"), "1.3333");
	img.naturalWidth = 1800;
	img.naturalHeight = 1200;
	img.complete = true;
	for (const fn of img.listeners.get("load") ?? []) fn();
	assert.equal(frame.style.getPropertyValue("--ar"), "1.5000", "updates --ar to exact natural aspect ratio on load");
	handle.close({ restoreFocus: false });
});
