import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
const windowListeners = new Map();
globalThis.window ??= globalThis;
globalThis.window.addEventListener = (type, fn) => {
	const set = windowListeners.get(type) ?? new Set();
	set.add(fn);
	windowListeners.set(type, set);
};
globalThis.window.removeEventListener = (type, fn) => {
	windowListeners.get(type)?.delete(fn);
};
globalThis.window.innerWidth = 390;
globalThis.window.innerHeight = 844;
globalThis.CSS ??= { escape: (s) => String(s).replace(/["\\]/g, "\\$&") };
if (!document.head) document.head = document.createElement("head");

const { mountScans } = await import("../../apps/web/src/tidy/scans-room.mjs");
const {
	compactQueueCount, computeFaceZoomTransform, preferredAgePerson, recognizedPeopleForTargets,
} = await import("../../apps/web/src/tidy/scans-logic.mjs");

function flush(ms = 20) {
	return new Promise((resolve) => setTimeout(resolve, ms));
}

function makeMobileFixture() {
	const writes = [];
	const toasts = [];
	const peopleIndex = [
		{ id: "p_noborn", name: "Kari Sol", born: null, photoCount: 12 },
		{ id: "p_elise", name: "Elise Holm", born: "2012-05-10", photoCount: 64 },
		{ id: "p_henrik", name: "Henrik Holm", born: "2008-09-02", photoCount: 45 },
	];

	const sessionPayload = {
		counts: { scans: 14, notDated: 12, sessions: 2, undatedSessions: 2, waitingSessions: 2, waitingScans: 12, datedSessions: 0 },
		page: { total: 2, offset: 0, limit: 10 },
		sessions: [
			{
				key: "sess_family",
				scannerKey: "Epson FastFoto",
				sourceKind: "scan",
				scannedAt: "2024-03-10T10:00:00",
				photos: [
					{
						minnexItemId: "ph_mix",
						displayName: "Summer_Yard_01.jpg",
						aspectRatio: 1.3333,
						quarterTurns: 0,
						date: null,
						// Kari (no birth year) comes BEFORE Elise (born 2012) to verify auto-selection prefers person with birth year.
						people: [
							{ personId: "p_noborn", name: "Kari Sol", born: null },
							{ personId: "p_elise", name: "Elise Holm", born: "2012-05-10" },
							{ personId: "p_henrik", name: "Henrik Holm", born: "2008-09-02" },
						],
						unnamedFaces: 1,
					},
					{
						minnexItemId: "ph_noborn",
						displayName: "Only_Kari.jpg",
						aspectRatio: 1.3333,
						quarterTurns: 0,
						date: null,
						people: [{ personId: "p_noborn", name: "Kari Sol", born: null }],
						unnamedFaces: 0,
					},
					{
						minnexItemId: "ph_dated",
						displayName: "Already_Dated.jpg",
						aspectRatio: 1.3333,
						quarterTurns: 0,
						date: { kind: "rough", precision: "year", year: 2017 },
						people: [{ personId: "p_elise", name: "Elise Holm", born: "2012-05-10" }],
						unnamedFaces: 0,
					},
				],
			},
			{
				key: "sess_late_faces",
				scannerKey: "WhatsApp",
				sourceKind: "manual",
				scannedAt: "2025-11-05T12:00:00",
				photos: [
					{
						minnexItemId: "ph_fallback",
						displayName: "Late_Face.jpg",
						aspectRatio: 0.75,
						quarterTurns: 0,
						date: null,
						people: [],
						unnamedFaces: 0,
					},
				],
			},
		],
	};

	const hintsBySession = {
		sess_family: {
			session: "sess_family",
			sourceKind: "scan",
			scanYear: 2024,
			earliestPossibleYear: 2012,
			latestPossibleYear: 2024,
			multiEra: true,
			eraGroups: [
				{ key: "era_2018", label: "~2018", fromYear: 2018, toYear: 2018, year: 2018, precision: "about", summary: "Elise looks ~6", minnexItemIds: ["ph_mix"] },
				{ key: "era_2020", label: "~2020", fromYear: 2020, toYear: 2020, year: 2020, precision: "about", summary: "Later", minnexItemIds: ["ph_noborn"] },
			],
			photoClues: [
				{
					minnexItemId: "ph_mix",
					notBeforeYear: 2012,
					notAfterYear: 2024,
					suggestedYear: 2018,
					suggestedLabel: "Roughly 2018",
					clueSummary: "Elise looks ~6 yrs",
					defaultAge: null,
					faces: [
						{ faceId: "f_kari", copies: ["f_kari"], box: [0.22, 0.42, 0.14, 0.19], personId: "p_noborn", name: "Kari Sol", born: null, ageEst: 38.0, ageClass: "middle" },
						{ faceId: "f_elise", copies: ["f_elise"], box: [0.48, 0.46, 0.15, 0.20], personId: "p_elise", name: "Elise Holm", born: "2012-05-10", ageEst: 6.1, ageClass: "child" },
						{ faceId: "f_henrik", copies: ["f_henrik"], box: [0.72, 0.44, 0.14, 0.19], personId: "p_henrik", name: "Henrik Holm", born: "2008-09-02", ageEst: 9.8, ageClass: "child" },
						{ faceId: "f_unk", copies: ["f_unk"], box: [0.88, 0.36, 0.12, 0.18], personId: null, name: null, born: null, ageEst: 31.0, ageClass: "young_adult" },
					],
				},
				{
					minnexItemId: "ph_noborn",
					notBeforeYear: null,
					notAfterYear: 2024,
					suggestedYear: null,
					faces: [
						{ faceId: "f_kari_only", copies: ["f_kari_only"], box: [0.5, 0.4, 0.18, 0.22], personId: "p_noborn", name: "Kari Sol", born: null, ageEst: 39.0 },
					],
				},
			],
			hints: [],
		},
		sess_late_faces: {
			session: "sess_late_faces",
			sourceKind: "manual",
			scanYear: 2025,
			multiEra: false,
			eraGroups: [],
			photoClues: [],
			hints: [],
		},
	};

	const app = {
		tidy: {
			scans: async () => structuredClone(sessionPayload),
			scanHints: async (key) => structuredClone(hintsBySession[key]),
			setDate: async (ids, date) => { writes.push({ op: "setDate", ids, date }); return { group: "g1" }; },
			setRoughDate: async (ids, rough, hint) => { writes.push({ op: "setRoughDate", ids, rough, hint }); return { group: "g2" }; },
			setAgeDate: async (ids, personId, months) => { writes.push({ op: "setAgeDate", ids, personId, months }); return { group: "g3" }; },
			clearRoughDates: async (ids) => { writes.push({ op: "clearRoughDates", ids }); return { group: "g4" }; },
			turn: async (ids, dir) => { writes.push({ op: "turn", ids, dir }); return { group: "g5" }; },
			markNotScan: async (ids) => { writes.push({ op: "markNotScan", ids }); return { group: "g6" }; },
			unmarkScan: async (ids) => { writes.push({ op: "unmarkScan", ids }); return { group: "g8" }; },
			dismissRoughSort: async (autoIds, manualIds) => { writes.push({ op: "dismissRoughSort", autoIds, manualIds }); return { group: "g9" }; },
			setBorn: async (personId, born) => { writes.push({ op: "setBorn", personId, born }); return { group: "g7" }; },
			undo: async (ans) => { writes.push({ op: "undo", ans }); },
		},
		engine: {
			client: {
				get: async (path) => {
					if (path.includes("/people")) return { people: structuredClone(peopleIndex) };
					if (path.includes("/minnex-items/ph_fallback/faces")) {
						return {
							faces: [
								{ faceId: "f_fb_elise", box: [0.52, 0.44, 0.16, 0.22], owner: { personId: "p_elise", by: "user" }, attributes: { age: { est: 7.0 } } },
							],
							unnamed: [],
						};
					}
					return {};
				},
				post: async () => ({ changeSetId: "cs1" }),
			},
			items: {
				thumbnailUrl: (id, size) => `/api/app/minnex-items/${id}/thumbnail?size=${size}`,
			},
		},
		context: {
			openPhoto: () => {},
		},
		go: () => {},
		said: (msg, ans, undo) => toasts.push({ msg, ans, undo }),
		saidWith: (msg, undo) => toasts.push({ msg, undo }),
	};

	return { app, writes, toasts };
}

test("pure helpers: compactQueueCount, preferredAgePerson, and edge-clamped computeFaceZoomTransform", () => {
	assert.equal(compactQueueCount({ notDated: 12, undatedSessions: 2 }), "12 left");
	assert.equal(compactQueueCount({ notDated: 0, datedSessions: 1, scans: 4 }), "All dated");
	assert.equal(compactQueueCount({ notDated: 0, datedSessions: 0, scans: 0 }), "0 left");

	const picked = preferredAgePerson([
		{ id: "a", name: "Kari", born: null },
		{ id: "b", name: "Elise", born: "2012-05-10" },
		{ id: "c", name: "Henrik", born: "2008-09-02" },
	]);
	assert.equal(picked?.id, "b", "preferredAgePerson chooses first person with a birth year");
	assert.equal(preferredAgePerson([{ id: "a", name: "Kari", born: null }])?.id, "a", "falls back to first named person when none have birth year");

	const rec = recognizedPeopleForTargets([], {
		personLookup: (id) => ({ p_elise: { id: "p_elise", name: "Elise", born: "2012" } }[id]),
		activeFaces: [{ faceId: "f1", personId: "p_elise" }],
	});
	assert.equal(rec.activePerson?.id, "p_elise", "recognizedPeopleForTargets recognizes fallback activeFaces");

	const centered = computeFaceZoomTransform([0.5, 0.5, 0.16, 0.2]);
	assert.ok(centered && centered.scale >= 2.0 && centered.scale <= 4.2);
	assert.equal(centered.tx, 0);
	assert.equal(centered.ty, 0);
	assert.match(centered.css, /^scale\([\d.]+\) translate\(-?[\d.]+%, -?[\d.]+%\)$/);

	// Corner face is strictly edge-clamped so zoom never exposes empty frame margins.
	const corner = computeFaceZoomTransform([0.05, 0.05, 0.15, 0.15]);
	assert.ok(corner);
	const maxShift = (corner.scale - 1) / (2 * corner.scale);
	assert.ok(Math.abs(corner.tx) <= maxShift + 1e-6);
	assert.ok(Math.abs(corner.ty) <= maxShift + 1e-6);
	assert.equal(computeFaceZoomTransform(null), null);
});

test("Mobile Rough sort queue: radically slimmed compact header, single-row hscroll clue strip, and unified Library circular selection + dock", async () => {
	body.classList.add("mobile");
	globalThis.window.innerWidth = 390;
	globalThis.window.innerHeight = 844;
	const host = document.createElement("div");
	body.append(host);
	const { app } = makeMobileFixture();
	const room = mountScans(host, app);
	room.show(new URLSearchParams(), true);
	await flush(35);

	// 1. Compact single-row mobile header: Rough sort + "12 left" count pill + filter toggle + Select toggle.
	assert.ok(host.classList.contains("sc-is-mobile"));
	const countPill = host.querySelector("[data-count-pill]");
	assert.equal(countPill?.textContent, "12 left");
	assert.equal(countPill?.hidden, false);

	const filterToggle = host.querySelector('[data-act="toggle-filters"]');
	assert.ok(filterToggle, "Mobile header includes compact filter toggle button");
	assert.equal(filterToggle.getAttribute("aria-expanded"), "false");
	assert.equal(host.querySelector(".sc-head")?.classList.contains("filters-open"), false);
	click(filterToggle);
	assert.equal(host.querySelector(".sc-head")?.classList.contains("filters-open"), true, "Tapping filter toggle expands session filter tabs");
	assert.equal(filterToggle.getAttribute("aria-expanded"), "true");
	click(filterToggle);
	assert.equal(host.querySelector(".sc-head")?.classList.contains("filters-open"), false);

	// Mobile session collapses redundant meta pills & stacked status tab bars into 1 compact line + single-row hscroll clue strip.
	const firstSession = host.querySelector('section.sc-session[data-session="sess_family"]');
	assert.ok(firstSession?.classList.contains("is-mob-session"));
	assert.equal(firstSession.querySelector(".sc-meta-pills"), null, "Mobile session hides bulky meta-pill stack");
	assert.equal(firstSession.querySelector(".sc-status-tabs"), null, "Mobile session omits duplicate full-width status tab bar");
	const clueStrip = firstSession.querySelector("[data-hscroll-clues]");
	assert.ok(clueStrip, "Single-row clue strip is present");
	const clueWrap = clueStrip.parentElement;
	assert.ok(clueWrap?.classList.contains("hscroll-wrap"), "Clue strip is enhanced with enhanceHorizontalScroll (.hscroll-wrap)");
	assert.ok(clueStrip.classList.contains("hscroll-track"), "Clue strip carries .hscroll-track (zero native scrollbar)");
	assert.equal(clueWrap.style.getPropertyValue("--hscroll-surface"), "var(--bg)", "Mobile clue strip edge fade uses var(--bg)");

	// 2. Unified Library-style circular selection check badge (.sc-choose > .selmark.sc-selmark) + .sel card outline + Library-style .sc-sel-dock with hscroll.
	const card = firstSession.querySelector('.sc-card-tile[data-photo="ph_mix"]');
	const chooseBtn = card?.querySelector('.sc-choose[data-act="pick"]');
	assert.ok(chooseBtn?.querySelector(".selmark.sc-selmark"), "Card selection button uses unified .selmark circular check badge");
	assert.equal(card.classList.contains("sel"), false);

	click(chooseBtn);
	const selectedCard = host.querySelector('.sc-card-tile[data-photo="ph_mix"]');
	assert.ok(selectedCard?.classList.contains("selected") && selectedCard?.classList.contains("sel"), "Selected card carries unified .sel class");
	assert.equal(selectedCard.querySelector(".sc-choose")?.getAttribute("aria-pressed"), "true");

	const dock = host.querySelector("[data-dock]");
	assert.equal(dock.hidden, false);
	const dockBar = dock.querySelector(".sc-sel-dock.is-mob");
	assert.ok(dockBar, "Unified Library-style mobile selection dock renders");
	assert.ok(dockBar.querySelector(".sb-n.sc-dock-head"), "Selection dock shares Library .sb-n header layout");
	const dockActions = dockBar.querySelector("[data-hscroll-dock]");
	assert.ok(dockActions?.parentElement?.classList.contains("hscroll-wrap"), "Selection dock actions strip is wired with enhanceHorizontalScroll");
	assert.ok(dockBar.querySelector('[data-act="dock-date"]'));
	assert.ok(dockBar.querySelector('[data-act="dock-rotate"]'));
	assert.ok(dockBar.querySelector('[data-act="dock-remove"]'));
	assert.ok(dockBar.querySelector('[data-act="clear-all-sel"]'));

	click(dockBar.querySelector('[data-act="clear-all-sel"]'));
	assert.equal(dock.hidden, true);

	room.destroy();
	host.remove();
	body.classList.remove("mobile");
});

test("Hero-first Mobile Date Modal: auto-selects known person with birth year, zoom-to-face, face strip hscroll, live Literata age->year calculation, and Not a scan", async () => {
	body.classList.add("mobile");
	globalThis.window.innerWidth = 390;
	globalThis.window.innerHeight = 844;
	const host = document.createElement("div");
	body.append(host);
	const { app, writes } = makeMobileFixture();
	const room = mountScans(host, app);
	room.show(new URLSearchParams(), true);
	await flush(35);

	// Open ph_mix where Kari (no birth year) precedes Elise (born 2012) and Henrik (born 2008).
	click(host.querySelector('[data-act="open-date"][data-photo="ph_mix"]'));
	await flush(15);

	const modal = host.querySelector('[data-modal="date"]');
	assert.ok(modal?.classList.contains("is-mobile"));

	// Ultra-slim single-line header with back link, index, filename, and close × button.
	assert.match(modal.querySelector(".dm-head")?.textContent ?? "", /‹ Rough sort/);
	assert.match(modal.querySelector(".dm-mob-file")?.textContent ?? "", /Summer_Yard_01\.jpg/);
	assert.ok(modal.querySelector(".dm-mob-close[data-modal-close]"), "Mobile modal header includes explicit close button");

	// Immediate clickable face strip directly beneath the photo with circular crops + names + birth years + hscroll.
	const faceStripBar = modal.querySelector("[data-dm-face-strip]");
	assert.ok(faceStripBar, "Immediate clickable face strip renders directly beneath photo");
	const faceStripTrack = faceStripBar.querySelector("[data-hscroll-faces]");
	assert.ok(faceStripTrack?.parentElement?.classList.contains("hscroll-wrap"), "Face strip is wired with enhanceHorizontalScroll");
	const eliseStripBtn = faceStripBar.querySelector('[data-face-strip-person="p_elise"]');
	assert.ok(eliseStripBtn?.classList.contains("on"), "Elise (first person with birth year) is auto-selected over Kari (no birth year)");
	assert.match(eliseStripBtn.innerHTML, /\/api\/app\/faces\/f_elise\/crop/, "Face strip renders circular face crop URL");
	assert.match(eliseStripBtn.textContent, /Elise/);
	assert.match(eliseStripBtn.textContent, /b\. 2012/);
	assert.ok(faceStripBar.querySelector('[data-face-strip-name="f_unk"]'), "Face strip includes unnamed face quick-name chip");

	// Age -> Year setter is immediately visible with selected person badge, live serif readout, and tactile stepper + slider.
	assert.equal(modal.querySelector('[data-insp-mode="age"]')?.getAttribute("aria-selected"), "true", "Auto-opens in By age tab");
	assert.match(modal.querySelector(".ds-person-badge")?.textContent ?? "", /Elise.*born 2012/);
	assert.equal(modal.querySelector(".sci-val")?.textContent, "6 yrs");
	assert.equal(modal.querySelector("[data-live-date]")?.textContent, "Roughly 2018");
	assert.match(modal.querySelector(".dm-save-primary")?.textContent ?? "", /Save Roughly 2018 & next/);

	// Stepping age updates live serif date readout & Save CTA immediately (6 yrs -> 8 yrs => 2012 + 8 = 2020).
	const imgBefore = modal.querySelector("[data-dm-img]");
	click(modal.querySelector('[data-age-step="1"]'));
	click(host.querySelector('[data-age-step="1"]'));
	assert.equal(host.querySelector(".sci-val")?.textContent, "8 yrs");
	assert.equal(host.querySelector("[data-live-date]")?.textContent, "Roughly 2020");
	assert.match(host.querySelector(".dm-save-primary")?.textContent ?? "", /Save Roughly 2020 & next/);
	assert.equal(host.querySelector("[data-dm-img]"), imgBefore, "Stepping age preserves photo <img> node");

	// Slider input updates live date readout synchronously without rebuilding the DOM.
	const slider = host.querySelector("[data-age-slider]");
	slider.value = "4";
	for (const fn of host.listeners.get("input") ?? []) fn({ type: "input", target: slider });
	assert.equal(host.querySelector(".sci-val")?.textContent, "4 yrs");
	assert.equal(host.querySelector("[data-live-date]")?.textContent, "Roughly 2016");
	assert.match(host.querySelector(".dm-save-primary")?.textContent ?? "", /Save Roughly 2016 & next/);

	// Switching Precision segmented pill to Year (exact) updates live readout from "Roughly 2016" -> "2016".
	click(host.querySelector('[data-age-prec="year"]'));
	assert.equal(host.querySelector("[data-live-date]")?.textContent, "2016");
	assert.match(host.querySelector(".dm-save-primary")?.textContent ?? "", /Save 2016 & next/);

	// Zoom-to-face toggle zooms smoothly onto Elise's face box, and tapping Henrik pans zoom to Henrik!
	const zoomBtn = host.querySelector('[data-act="toggle-face-zoom"]');
	assert.ok(zoomBtn, "Photo toolbar includes Zoom face toggle");
	assert.equal(zoomBtn.getAttribute("aria-pressed"), "false");
	click(zoomBtn);
	assert.equal(host.querySelector("[data-dm-frame]")?.classList.contains("is-face-zoomed"), true);
	assert.match(host.querySelector("[data-dm-zoom]")?.style.getPropertyValue("transform") ?? "", /^scale\(/);
	assert.equal(host.querySelector('[data-act="toggle-face-zoom"]')?.getAttribute("aria-pressed"), "true");

	// Clicking Henrik in the face strip switches person to Henrik (born 2008, ~10 yrs => 2018) AND keeps zoom focused on Henrik!
	click(host.querySelector('[data-face-strip-person="p_henrik"]'));
	assert.match(host.querySelector(".ds-person-badge")?.textContent ?? "", /Henrik.*born 2008/);
	assert.equal(host.querySelector(".sci-val")?.textContent, "10 yrs");
	assert.equal(host.querySelector("[data-live-date]")?.textContent, "2018");
	assert.equal(host.querySelector("[data-dm-frame]")?.classList.contains("is-face-zoomed"), true);

	// Tapping active Henrik avatar again toggles zoom back out to full photo.
	click(host.querySelector('[data-face-strip-person="p_henrik"]'));
	assert.equal(host.querySelector("[data-dm-frame]")?.classList.contains("is-face-zoomed"), false);
	assert.equal(host.querySelector("[data-dm-zoom]")?.style.getPropertyValue("transform") ?? "", "");

	// Quiet Skip and Not a scan actions are immediately reachable in footer.
	assert.ok(host.querySelector('.dm-foot [data-modal-step="1"]'), "Skip button is in modal footer");
	const notScanBtn = host.querySelector('.dm-foot [data-act="modal-notscan"]');
	assert.ok(notScanBtn, "Not a scan button is in modal footer");
	assert.equal(notScanBtn.textContent, "Not a scan");

	// Direct manual date entry is 1 tap away in By date tab.
	click(host.querySelector('[data-insp-mode="date"]'));
	assert.equal(host.querySelector('[data-insp-mode="date"]')?.getAttribute("aria-selected"), "true");
	assert.ok(host.querySelector('[data-date-span="day"]'));
	assert.ok(host.querySelector('[data-date-span="range"]'));

	// Photo with only a named person missing birth year opens By age with inline Set birth year immediately visible.
	click(host.querySelector("[data-modal-close]"));
	click(host.querySelector('[data-act="open-date"][data-photo="ph_noborn"]'));
	await flush(15);
	assert.equal(host.querySelector('[data-insp-mode="age"]')?.getAttribute("aria-selected"), "true");
	assert.ok(host.querySelector('[data-insp-born="p_noborn"]'), "Inline Set birth year field renders immediately for known person without birth year");
	assert.match(host.querySelector(".dm-setter")?.textContent ?? "", /Set birth year/);

	// Photo whose recognized person arrives via async facesOfItem fallback auto-activates By age for that person!
	click(host.querySelector("[data-modal-close]"));
	click(host.querySelector('[data-act="open-date"][data-photo="ph_fallback"]'));
	await flush(30);
	assert.equal(host.querySelector('[data-insp-mode="age"]')?.getAttribute("aria-selected"), "true", "Late-arriving fallback face auto-switches untouched modal to By age");
	assert.match(host.querySelector(".ds-person-badge")?.textContent ?? "", /Elise.*born 2012/);
	assert.equal(host.querySelector(".sci-val")?.textContent, "7 yrs");
	assert.equal(host.querySelector("[data-live-date]")?.textContent, "Roughly 2019");

	// Clicking modal Remove on manual photo triggers unmarkScan cleanly.
	const removeBtn = host.querySelector('.dm-foot [data-act="modal-notscan"]');
	assert.equal(removeBtn?.textContent, "Remove");
	click(removeBtn);
	await flush(20);
	assert.equal(writes.at(-1)?.op, "unmarkScan");
	assert.deepEqual(writes.at(-1)?.ids, ["ph_fallback"]);

	room.destroy();
	host.remove();
	body.classList.remove("mobile");
});

test("scans.css enforces hero-first 34vh mobile photo viewport, unified 22px circular check badge, and warm Literata live date readout", () => {
	const css = readFileSync(new URL("../../apps/web/src/tidy/scans.css", import.meta.url), "utf8");
	assert.match(css, /\.dm-backdrop\.is-mobile \.dm-canvas \{[^}]*max-height:\s*34vh/s);
	assert.match(css, /\.sc-selmark \{[^}]*width:\s*1\.375rem;[^}]*height:\s*1\.375rem;[^}]*border-radius:\s*50%/s);
	assert.match(css, /\.ds-live-date \{[^}]*var\(--serif\)/s);
	assert.match(css, /\.dm-stage-zoom \{[^}]*transition:\s*transform/s);
});
