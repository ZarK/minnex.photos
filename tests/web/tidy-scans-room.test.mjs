import assert from "node:assert/strict";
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
globalThis.window.innerWidth = 1440;
globalThis.window.innerHeight = 900;
globalThis.CSS ??= { escape: (s) => String(s).replace(/["\\]/g, "\\$&") };
if (!document.head) document.head = document.createElement("head");

const { mountScans } = await import("../../apps/web/src/tidy/scans-room.mjs");

function flush(ms = 20) {
	return new Promise((resolve) => setTimeout(resolve, ms));
}

function sendWindowKey(key, extra = {}) {
	const event = {
		type: "keydown",
		key,
		target: body,
		preventDefault() { this.defaultPrevented = true; },
		...extra,
	};
	for (const fn of [...(windowListeners.get("keydown") ?? [])]) fn(event);
	return event;
}

function makeFixtureApp() {
	const writes = [];
	const opened = [];
	const toasts = [];
	const peopleIndex = [
		{ id: "p1", name: "Nora Lind", born: "1978-11-12", photoCount: 40 },
		{ id: "p2", name: "Erik Lind", born: "1971-04-03", photoCount: 35 },
		{ id: "p3", name: "Kari", born: null, photoCount: 8 },
		{ id: "p4", name: "Olav Lind", born: "1945-06-15", photoCount: 22 },
	];
	const sessionPayload = {
		counts: { scans: 5, notDated: 4, sessions: 2, undatedSessions: 2, waitingSessions: 2, waitingScans: 4, datedSessions: 0 },
		page: { total: 2, offset: 0, limit: 10 },
		sessions: [
			{
				key: "sess_canon",
				scannerKey: "Canon MG8200 series",
				sourceKind: "scan",
				scannedAt: "2013-04-28T11:20:00",
				photos: [
					{
						minnexItemId: "s1",
						displayName: "Scan_01.jpg",
						aspectRatio: 1.3333,
						quarterTurns: 0,
						date: null,
						people: [
							{ personId: "p1", name: "Nora Lind", born: "1978-11-12" },
							{ personId: "p2", name: "Erik Lind", born: "1971-04-03" },
						],
						unnamedFaces: 1,
					},
					{
						minnexItemId: "s2",
						displayName: "Scan_02.jpg",
						aspectRatio: 1.3333,
						quarterTurns: 0,
						date: null,
						people: [{ personId: "p1", name: "Nora Lind", born: "1978-11-12" }],
						unnamedFaces: 0,
					},
					{
						minnexItemId: "s3",
						displayName: "Scan_03.jpg",
						aspectRatio: 1.3333,
						quarterTurns: 0,
						date: { kind: "rough", precision: "year", year: 1979 },
						people: [{ personId: "p1", name: "Nora Lind", born: "1978-11-12" }],
						unnamedFaces: 0,
					},
				],
			},
			{
				key: "sess_snap",
				scannerKey: "Snapchat",
				sourceKind: "manual",
				scannedAt: "2026-12-20T09:00:00",
				photos: [
					{
						minnexItemId: "m1",
						displayName: "Snap_01.jpg",
						aspectRatio: 0.75,
						quarterTurns: 0,
						date: null,
						people: [{ personId: "p3", name: "Kari", born: null }],
						unnamedFaces: 0,
					},
					{
						minnexItemId: "m2",
						displayName: "Snap_02.jpg",
						aspectRatio: 1.3333,
						quarterTurns: 0,
						date: null,
						people: [],
						unnamedFaces: 1,
					},
				],
			},
		],
	};

	const hintsBySession = {
		sess_canon: {
			session: "sess_canon",
			sourceKind: "scan",
			scanYear: 2013,
			earliestPossibleYear: 1978,
			latestPossibleYear: 2013,
			multiEra: true,
			eraGroups: [
				{ key: "era_1979_1980", label: "~1979–80", fromYear: 1979, toYear: 1980, year: 1979, precision: "range", summary: "Nora looks a toddler", minnexItemIds: ["s1", "s3"] },
				{ key: "era_1983_1985", label: "~1983–85", fromYear: 1983, toYear: 1985, year: 1984, precision: "range", summary: "Nora looks a child", minnexItemIds: ["s2"] },
			],
			photoClues: [
				{
					minnexItemId: "s1",
					notBeforeYear: 1978,
					notAfterYear: 2013,
					suggestedYear: 1980,
					suggestedLabel: "Roughly 1980",
					clueSummary: "2 age clues agree on 1980",
					defaultAge: { personId: "p1", unit: "years", value: 2 },
					hasLookAlikeConflict: false,
					supportingReadings: [
						{ personId: "p1", name: "Nora Lind", ageEst: 2.1, looks: "a toddler" },
						{ personId: "p2", name: "Erik Lind", ageEst: 9.0, looks: "a child" },
					],
					faces: [
						{ faceId: "f_nora_1", copies: ["f_nora_1"], box: [0.33, 0.48, 0.14, 0.20], personId: "p1", name: "Nora Lind", born: "1978-11-12", ageEst: 2.1, ageSd: 0.7, ageClass: "toddler", ageTier2: true },
						{ faceId: "f_erik_1", copies: ["f_erik_1"], box: [0.58, 0.46, 0.13, 0.19], personId: "p2", name: "Erik Lind", born: "1971-04-03", ageEst: 9.0, ageSd: 1.5, ageClass: "child", ageTier2: true },
						{ faceId: "f_unk_1", copies: ["f_unk_1", "f_unk_1_dup"], box: [0.76, 0.32, 0.14, 0.21], personId: null, name: null, born: null, ageEst: 34.8, ageSd: 2.8, ageClass: "young_adult", ageTier2: true },
					],
				},
				{
					minnexItemId: "s2",
					notBeforeYear: 1978,
					notAfterYear: 2013,
					suggestedYear: 1983,
					suggestedLabel: "Roughly 1983",
					clueSummary: "Nora looks a child",
					defaultAge: { personId: "p1", unit: "years", value: 5 },
					hasLookAlikeConflict: true,
					faces: [
						{ faceId: "f_nora_2", copies: ["f_nora_2"], box: [0.45, 0.44, 0.15, 0.21], personId: "p1", name: "Nora Lind", born: "1978-11-12", ageEst: 5.1, ageSd: 1.1, ageClass: "child", ageTier2: true },
					],
				},
				{
					minnexItemId: "s3",
					notBeforeYear: 1978,
					notAfterYear: 2013,
					suggestedYear: 1980,
					suggestedLabel: "Roughly 1980",
					clueSummary: "Nora looks a toddler",
					defaultAge: { personId: "p1", unit: "years", value: 2 },
					hasLookAlikeConflict: false,
					faces: [
						{ faceId: "f_nora_3", copies: ["f_nora_3"], box: [0.42, 0.45, 0.14, 0.20], personId: "p1", name: "Nora Lind", born: "1978-11-12", ageEst: 2.0, ageSd: 0.7, ageClass: "toddler", ageTier2: true },
					],
				},
			],
			hints: [
				{
					kind: "similar_photos",
					precision: "month",
					year: 2009,
					month: 3,
					evidenceCount: 1,
					detail: {
						ageConflict: true,
						conflictReason: "Face ages point to ~1983, not March 2009.",
						scanItemIds: ["s2"],
						pairs: [{ scanItemId: "s2", matchItemId: "ref_2009", matchDate: "2009-03-14", matchCamera: "Canon EOS 450D", similarity: 0.91, collapsedCount: 2, ageConflict: true }],
					},
				},
			],
		},
		sess_snap: {
			session: "sess_snap",
			sourceKind: "manual",
			scanYear: 2026,
			earliestPossibleYear: null,
			latestPossibleYear: null,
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
					return {};
				},
				post: async (path, bodyPayload) => {
					writes.push({ op: "post", path, body: bodyPayload });
					if (path.includes("/candidates")) {
						return { candidates: [{ personId: "p4", name: "Olav Lind", score: 0.91 }] };
					}
					return { changeSetId: "cs_face_1" };
				},
			},
			items: {
				thumbnailUrl: (id, size) => `/api/app/minnex-items/${id}/thumbnail?size=${size}`,
			},
		},
		context: {
			openPhoto: (id, opts) => opened.push({ id, opts }),
		},
		go: () => {},
		said: (msg, ans, undo) => toasts.push({ msg, ans, undo }),
		saidWith: (msg, undo) => toasts.push({ msg, undo }),
	};

	return { app, writes, opened, toasts };
}

test("Desktop grid: click-to-date opens centered Date Modal, magnifier zooms without opening modal, preserved tile Rotate & Not a scan/Remove work", async () => {
	globalThis.window.innerWidth = 1440;
	globalThis.window.innerHeight = 900;
	const host = document.createElement("div");
	body.append(host);
	const { app, writes, opened, toasts } = makeFixtureApp();
	const room = mountScans(host, app);
	room.show(new URLSearchParams(), true);
	await flush(30);

	// Honest titles & metadata pills.
	assert.match(host.innerHTML, /<h1>Rough sort<\/h1>/);
	assert.match(host.innerHTML, /Scanned 28 Apr 2013/);
	assert.match(host.innerHTML, /Saved 20 Dec 2026/);
	assert.match(host.innerHTML, /Snapchat, added by you/);
	assert.match(host.innerHTML, /Earliest possible: <b>1978<\/b>/);

	// Preserved tile hover actions alongside explicit Zoom magnifier (.pp-look).
	assert.ok(host.querySelector('.sc-zoom-btn.pp-look[data-act="zoom"][data-photo="s1"]'));
	assert.ok(host.querySelector('[data-act="rotate"][data-photo="s1"]'));
	assert.equal(host.querySelector('[data-act="notscan"][data-photo="s1"]')?.getAttribute("aria-label"), "Not a scan");
	assert.equal(host.querySelector('[data-act="notscan"][data-photo="m1"]')?.getAttribute("aria-label"), "Remove from Rough sort");

	// Clicking explicit magnifier zooms WITHOUT opening Date Modal or entering multi-select.
	click(host.querySelector('[data-act="zoom"][data-photo="s1"]'));
	assert.equal(opened.length, 1);
	assert.equal(opened[0].id, "s1");
	assert.deepEqual(opened[0].opts.sequence, ["s1", "s2"]);
	assert.equal(host.querySelector('[data-modal="date"]'), null);

	// Clicking photo when 0 selected opens centered Single-Photo Date Modal directly.
	click(host.querySelector('[data-act="open-date"][data-photo="s1"]'));
	await flush(10);
	const modalEl = host.querySelector('[data-modal="date"]');
	assert.ok(modalEl, "Clicking photo with 0 selected opens Date Modal");
	assert.match(modalEl.innerHTML, /Nora.*~2 yrs/s);
	assert.match(modalEl.innerHTML, /Erik.*~9 yrs/s);
	assert.match(modalEl.innerHTML, /Unknown.*~35 yrs.*\+ Name/s);

	// U1: Detected age is clearly marked as detected & not saved yet.
	assert.match(modalEl.innerHTML, /Detected ~2 yrs/);
	assert.match(modalEl.innerHTML, /AI estimate/);

	// U4: Undated photo MUST NEVER show Revert / Clear saved date button!
	assert.equal(modalEl.querySelector("[data-revert-targets]"), null, "Undated photo must never show revert/clear saved date button");

	// U2: Years (2+) -> Baby (0–23 mo) -> Years (2+) MUST return 2 yr (never corrupt into 9 yr!).
	assert.equal(modalEl.querySelector(".sci-val")?.textContent, "2 yrs");
	click(modalEl.querySelector('[data-age-unit="months"]'));
	await flush(5);
	assert.equal(host.querySelector(".sci-val")?.textContent, "23 mo");
	assert.match(host.querySelector("[data-age-source]")?.innerHTML ?? "", /Reset to detected \(~2 yrs\)/);
	click(host.querySelector('[data-age-unit="years"]'));
	await flush(5);
	assert.equal(host.querySelector(".sci-val")?.textContent, "2 yrs", "2 yr -> Baby -> Years must restore 2 yr, NOT 9 yr");
	assert.match(host.querySelector("[data-age-source]")?.innerHTML ?? "", /Detected ~2 yrs/);

	// U3: Stepping away from detected age shows Edited + 1-click Reset to detected (~2 yrs), and clicking it snaps back.
	click(host.querySelector('[data-age-step="1"]'));
	await flush(5);
	assert.equal(host.querySelector(".sci-val")?.textContent, "3 yrs");
	const resetBtn = host.querySelector('[data-act="reset-detected-age"]');
	assert.ok(resetBtn, "Edited age displays 1-click Reset to detected button");
	assert.match(resetBtn.textContent, /Reset to detected \(~2 yrs\)/);
	click(resetBtn);
	await flush(5);
	assert.equal(host.querySelector(".sci-val")?.textContent, "2 yrs");
	assert.equal(host.querySelector('[data-act="reset-detected-age"]'), null);
	assert.match(host.querySelector("[data-age-source]")?.innerHTML ?? "", /Detected ~2 yrs/);

	// Clicking Erik's face box selects Erik as anchor and updates slider to Erik's detected ~9 yrs.
	click(host.querySelector('[data-face-pick="f_erik_1"]'));
	await flush(5);
	assert.equal(host.querySelector(".sci-val")?.textContent, "9 yrs");
	assert.match(host.querySelector("[data-age-source]")?.innerHTML ?? "", /Detected ~9 yrs/);

	// Inline "+ Name" on unknown face assigns copies[] via People picker and updates chips + supports Undo.
	click(host.querySelector('[data-name-face="f_unk_1"]'));
	await flush(15);
	assert.ok(host.querySelector('[data-name-pop="f_unk_1"]'), "Inline naming popover opens");
	const candBtn = host.querySelector('[data-name-picker] .pp-res button');
	assert.ok(candBtn, "Inline picker displays candidate Olav Lind");
	click(candBtn);
	await flush(25);
	const assignWrite = writes.find((w) => w.op === "post" && w.path.includes("/intent/faces.assign"));
	assert.ok(assignWrite, "Inline naming posts to /intent/faces.assign");
	assert.deepEqual(assignWrite.body.targets, ["f_unk_1", "f_unk_1_dup"]);
	assert.equal(assignWrite.body.payload.personId, "p4");
	assert.match(host.querySelector('[data-modal="date"]').innerHTML, /Olav/);
	assert.equal(host.querySelector('[data-name-pop="f_unk_1"]'), null);
	await toasts.at(-1).undo();
	await flush(10);
	assert.ok(writes.some((w) => w.op === "post" && w.path.includes("/intent/undo")), "Undo reverses inline naming");

	// On-photo Rotate ↺/↻ and Hide faces inside modal.
	click(host.querySelector('[data-act="modal-rot-r"]'));
	await flush(15);
	assert.equal(writes.at(-1).op, "turn");
	assert.equal(writes.at(-1).ids, "s1");
	click(host.querySelector('[data-act="toggle-faces"]'));
	assert.ok(host.querySelector('[data-dm-faces]')?.classList.contains("hidden-faces"));
	click(host.querySelector('[data-act="toggle-faces"]'));

	// Keyboard navigation: ArrowRight moves to s2, Esc closes modal.
	sendWindowKey("ArrowRight");
	await flush(10);
	assert.match(host.querySelector('[data-modal="date"]')?.innerHTML ?? "", /Scan_02\.jpg/);

	// Years (2+) + Month refinement saves May 1983 via setRoughDate.
	click(host.querySelector('[data-age-prec="month"]'));
	click(host.querySelector('[data-age-mo="5"]'));
	const saveBtn = host.querySelector(".dm-save-primary");
	assert.match(saveBtn.textContent, /Save May 1983 & next/);
	click(saveBtn);
	await flush(20);
	assert.equal(writes.at(-1).op, "setRoughDate");
	assert.deepEqual(writes.at(-1).ids, ["s2"]);
	assert.deepEqual(writes.at(-1).rough, { precision: "month", year: 1983, month: 5 });
	toasts.at(-1).undo();
	await flush(10);

	// By date -> Exact day renders Minnex day-picker (never native input[type=date]) and saves via setDate.
	click(host.querySelector('[data-insp-mode="date"]'));
	click(host.querySelector('[data-date-span="day"]'));
	const dayInp = host.querySelector("[data-insp-day]");
	assert.ok(dayInp);
	assert.equal(host.querySelector('input[type="date"]'), null);
	dayInp.value = "18 Dec 1983";
	for (const fn of host.listeners.get("input") ?? []) fn({ type: "input", target: dayInp });
	click(host.querySelector(".dm-save-primary"));
	await flush(20);
	assert.equal(writes.at(-1).op, "setDate");
	assert.equal(writes.at(-1).date, "1983-12-18");
	toasts.at(-1).undo();
	await flush(10);

	sendWindowKey("Escape");
	assert.equal(host.querySelector('[data-modal="date"]'), null);

	// U4: Opening an already-dated photo (s3 under Dated tab) shows quiet Saved date + Clear saved date link.
	click(host.querySelector('[data-act="status"][data-status="dated"][data-session="sess_canon"]'));
	click(host.querySelector('[data-act="open-date"][data-photo="s3"]'));
	await flush(10);
	const clearBtn = host.querySelector('[data-revert-targets="s3"]');
	assert.ok(clearBtn, "Dated photo shows quiet Clear saved date action");
	assert.equal(clearBtn.textContent, "Clear saved date");
	click(clearBtn);
	await flush(20);
	assert.equal(writes.at(-1).op, "clearRoughDates");
	assert.deepEqual(writes.at(-1).ids, ["s3"]);
	toasts.at(-1).undo();
	sendWindowKey("Escape");

	// Switch back to Undated tab for tile actions & compare modal.
	click(host.querySelector('[data-act="status"][data-status="undated"][data-session="sess_canon"]'));
	click(host.querySelector('[data-act="clue"][data-clue="similar"]'));
	assert.match(host.innerHTML, /Compare side-by-side/);
	click(host.querySelector('[data-act="open-compare"]'));
	assert.match(host.innerHTML, /Check look-alike match: March 2009/);
	assert.match(host.innerHTML, /Age mismatch:/);
	click(host.querySelector('[data-act="cmp-dismiss"]'));
	assert.equal(host.querySelector('[data-modal="compare"]'), null);

	// Direct tile Rotate, Not a scan, and manual Remove from Rough sort with Undo.
	click(host.querySelector('[data-act="rotate"][data-photo="s1"]'));
	await flush(15);
	assert.equal(writes.at(-1).op, "turn");
	assert.equal(writes.at(-1).ids, "s1");

	click(host.querySelector('[data-act="notscan"][data-photo="s1"]'));
	await flush(15);
	assert.equal(writes.at(-1).op, "markNotScan");
	assert.equal(host.querySelector('[data-photo="s1"]'), null);
	toasts.at(-1).undo();
	assert.ok(host.querySelector('[data-photo="s1"]'));

	click(host.querySelector('[data-act="notscan"][data-photo="m1"]'));
	await flush(15);
	assert.equal(writes.at(-1).op, "unmarkScan");
	assert.equal(toasts.at(-1).msg, "Removed from Rough sort.");
	toasts.at(-1).undo();
	assert.ok(host.querySelector('[data-photo="m1"]'));

	room.destroy();
	host.remove();
});

test("Multi-select mode, floating dock, and Multi-Photo Date Modal with filmstrip, outlier jump, and thumbnail × drop", async () => {
	globalThis.window.innerWidth = 1440;
	globalThis.window.innerHeight = 900;
	const host = document.createElement("div");
	body.append(host);
	const { app, writes, opened, toasts } = makeFixtureApp();
	const room = mountScans(host, app);
	room.show(new URLSearchParams(), true);
	await flush(30);

	// Switch sess_canon to All so s1 (~1980), s2 (~1983 outlier), s3 (~1980) are all visible.
	click(host.querySelector('[data-act="status"][data-status="all"][data-session="sess_canon"]'));
	await flush(5);

	// Clicking checkbox enters multi-select mode -> dock appears.
	click(host.querySelector('[data-act="pick"][data-photo="s1"]'));
	assert.equal(host.querySelector("[data-dock]").hidden, false);
	assert.match(host.querySelector("[data-dock]").innerHTML, /1.*photo selected/s);

	// Once >=1 photo is selected, clicking another card toggles selection instead of opening Date Modal,
	// while the magnifier still zooms!
	click(host.querySelector('[data-act="open-date"][data-photo="s2"]'));
	click(host.querySelector('[data-act="open-date"][data-photo="s3"]'));
	assert.equal(host.querySelector('[data-modal="date"]'), null);
	assert.match(host.querySelector("[data-dock]").innerHTML, /Date 3 photos/);
	click(host.querySelector('[data-act="zoom"][data-photo="s2"]'));
	assert.equal(opened.at(-1)?.id, "s2");

	// Open Multi-Photo Date Modal from floating dock.
	click(host.querySelector('[data-act="dock-date"]'));
	await flush(10);
	const modalEl = host.querySelector('[data-modal="date"]');
	assert.ok(modalEl, "Multi-photo Date Modal opens");
	assert.match(modalEl.innerHTML, /Dating 3 selected photos/);
	assert.match(modalEl.innerHTML, /2 of 3 photos fit 1980/);
	assert.match(modalEl.innerHTML, /Inspect ~1983\?/);

	// Edit age draft to 4 yrs, then click outlier jump -> switches preview photo while PRESERVING draft!
	click(modalEl.querySelector('[data-age-step="1"]')); // 2 -> 3
	click(host.querySelector('[data-age-step="1"]')); // 3 -> 4
	assert.equal(host.querySelector(".sci-val")?.textContent, "4 yrs");
	click(host.querySelector('[data-strip-jump="s2"]'));
	await flush(5);
	assert.match(host.querySelector('[data-modal="date"]').innerHTML, /Scan_02\.jpg/);
	assert.equal(host.querySelector(".sci-val")?.textContent, "4 yrs", "Filmstrip preview switch preserves user date draft");

	// Drop outlier s2 via filmstrip × button without closing modal; Undo restores it.
	click(host.querySelector('[data-strip-drop="s2"]'));
	await flush(10);
	assert.ok(host.querySelector('[data-modal="date"]'), "Dropping 1 outlier keeps modal open");
	assert.match(host.querySelector('[data-modal="date"]').innerHTML, /Dating 2 selected photos/);
	assert.match(host.querySelector(".dm-save-primary").textContent, /for 2 photos/);

	// Save for the remaining 2 photos closes modal and emits write for [s1, s3].
	click(host.querySelector(".dm-save-primary"));
	await flush(20);
	assert.equal(host.querySelector('[data-modal="date"]'), null);
	assert.deepEqual(writes.at(-1).ids, ["s1", "s3"]);

	// Group "Date group" button opens Multi-Photo Date Modal for manual Snapchat group.
	click(host.querySelector('[data-act="date-group"][data-session="sess_snap"]'));
	await flush(10);
	assert.match(host.querySelector('[data-modal="date"]').innerHTML, /Dating 2 selected photos/);

	// Mixed dock remove (auto + manual) uses atomic dismissRoughSort.
	sendWindowKey("Escape");
	click(host.querySelector('[data-act="pick"][data-photo="s2"]'));
	click(host.querySelector('[data-act="pick"][data-photo="m1"]'));
	click(host.querySelector('[data-act="dock-remove"]'));
	await flush(20);
	assert.equal(writes.at(-1).op, "dismissRoughSort");
	assert.deepEqual(writes.at(-1).autoIds, ["s2"]);
	assert.deepEqual(writes.at(-1).manualIds, ["m1"]);
	toasts.at(-1).undo();

	room.destroy();
	host.remove();
});

test("Responsive modalities: iPad Portrait 2-col deck, iPad Landscape split, and Mobile bottom sheet + multi-select", async () => {
	// iPad Portrait (768x1024)
	globalThis.window.innerWidth = 768;
	globalThis.window.innerHeight = 1024;
	const ipadHost = document.createElement("div");
	body.append(ipadHost);
	const { app: ipadApp } = makeFixtureApp();
	const ipadRoom = mountScans(ipadHost, ipadApp);
	ipadRoom.show(new URLSearchParams(), true);
	await flush(30);

	assert.ok(ipadHost.querySelector(".sc-grid-ipad"));
	click(ipadHost.querySelector('[data-act="open-date"][data-photo="s1"]'));
	assert.ok(ipadHost.querySelector(".dm-backdrop.is-ipad-portrait"));
	assert.ok(ipadHost.querySelector(".ipad-two-col"));
	assert.match(ipadHost.querySelector(".dm-save-primary").textContent, /& next/);
	ipadRoom.destroy();
	ipadHost.remove();

	// iPad Landscape (1024x768)
	globalThis.window.innerWidth = 1024;
	globalThis.window.innerHeight = 768;
	const ipadLandHost = document.createElement("div");
	body.append(ipadLandHost);
	const { app: ipadLandApp } = makeFixtureApp();
	const ipadLandRoom = mountScans(ipadLandHost, ipadLandApp);
	ipadLandRoom.show(new URLSearchParams(), true);
	await flush(30);

	assert.ok(ipadLandHost.querySelector(".sc-grid-ipad"));
	click(ipadLandHost.querySelector('[data-act="open-date"][data-photo="s1"]'));
	assert.ok(ipadLandHost.querySelector(".dm-backdrop.is-ipad-landscape"));
	assert.equal(ipadLandHost.querySelector(".ipad-two-col"), null);
	ipadLandRoom.destroy();
	ipadLandHost.remove();

	// Mobile (390x844)
	globalThis.window.innerWidth = 390;
	globalThis.window.innerHeight = 844;
	const mobHost = document.createElement("div");
	body.append(mobHost);
	const { app: mobApp } = makeFixtureApp();
	const mobRoom = mountScans(mobHost, mobApp);
	mobRoom.show(new URLSearchParams(), true);
	await flush(30);

	assert.ok(mobHost.querySelector(".sc-grid-mobile"));
	click(mobHost.querySelector('[data-act="open-date"][data-photo="s1"]'));
	assert.ok(mobHost.querySelector(".dm-backdrop.is-mobile"));
	const mobUnkPill = mobHost.querySelector('[data-face-pick="f_unk_1"] .dm-face-pill');
	assert.ok(mobUnkPill, "Mobile unknown face pill sits inside clickable face button");
	click(mobUnkPill);
	await flush(15);
	assert.ok(mobHost.querySelector('[data-name-pop="f_unk_1"]'), "Tapping unknown face pill on Mobile opens naming popover");
	click(mobHost.querySelector("[data-modal-close]"));
	assert.equal(mobHost.querySelector('[data-modal="date"]'), null);

	// Mobile Select mode -> floating dock (with Date, Rotate, Remove, Clear) -> Multi-Photo Mobile Date Modal.
	click(mobHost.querySelector('[data-act="toggle-select"]'));
	click(mobHost.querySelector('[data-act="open-date"][data-photo="s1"]'));
	click(mobHost.querySelector('[data-act="open-date"][data-photo="s2"]'));
	const mobDock = mobHost.querySelector("[data-dock]");
	assert.match(mobDock.innerHTML, /Date 2/);
	assert.ok(mobDock.querySelector('[data-act="dock-rotate"]'), "Mobile dock preserves Rotate action");
	assert.ok(mobDock.querySelector('[data-act="dock-remove"]'), "Mobile dock preserves Remove / Not a scan action");
	click(mobDock.querySelector('[data-act="dock-date"]'));
	assert.ok(mobHost.querySelector(".dm-backdrop.is-mobile"));
	assert.ok(mobHost.querySelector(".dm-strip"));
	assert.match(mobHost.querySelector(".dm-save-primary").textContent, /for 2 photos/);

	mobRoom.destroy();
	mobHost.remove();
});

test("scans room aborts in-flight list and scanHints fetches on hide and serializes Save against double clicks", async () => {
	globalThis.window.innerWidth = 1440;
	globalThis.window.innerHeight = 900;
	const host = document.createElement("div");
	body.append(host);
	const { app } = makeFixtureApp();
	const listSignals = [];
	const signals = [];
	const hintResolvers = [];
	let resolveSave;
	let saveCalls = 0;
	const origScans = app.tidy.scans;
	app.tidy.scans = (opts) => {
		if (opts?.signal) listSignals.push(opts.signal);
		return origScans(opts);
	};
	app.tidy.scanHints = (_key, opts) => {
		if (opts?.signal) signals.push(opts.signal);
		return new Promise((resolve) => { hintResolvers.push(resolve); });
	};
	app.tidy.setRoughDate = () => {
		saveCalls += 1;
		return new Promise((resolve) => { resolveSave = resolve; });
	};
	app.tidy.setAgeDate = () => {
		saveCalls += 1;
		return new Promise((resolve) => { resolveSave = resolve; });
	};

	const room = mountScans(host, app);
	room.show(new URLSearchParams(), true);
	await flush(25);
	assert.ok(listSignals.length >= 1, "tidy.scans should receive an AbortSignal");
	assert.equal(listSignals[0].aborted, false);
	assert.ok(signals.length >= 1, "scanHints should receive an AbortSignal");
	assert.equal(signals[0].aborted, false);

	// Open modal and double-click Save while first write is in flight -> only 1 API write.
	click(host.querySelector('[data-act="open-date"][data-photo="s1"]'));
	const saveBtn = host.querySelector(".dm-save-primary");
	assert.ok(saveBtn && !saveBtn.disabled);
	click(saveBtn);
	assert.equal(saveBtn.disabled, true);
	click(saveBtn);
	assert.equal(saveCalls, 1);

	resolveSave({ group: "g_save_1" });
	await flush(25);

	const latestListSignal = listSignals.at(-1);
	const latestSignal = signals.at(-1);
	room.hide();
	assert.equal(latestListSignal.aborted, true);
	assert.equal(latestSignal.aborted, true);
	for (const done of hintResolvers) done(null);

	room.destroy();
	host.remove();
});

test("scans room surfaces scanHints errors with Retry and caps post-write clue reloads at HINTS_AT_ONCE=3", async () => {
	globalThis.window.innerWidth = 1440;
	globalThis.window.innerHeight = 900;
	const host = document.createElement("div");
	body.append(host);
	const { app } = makeFixtureApp();

	let failFirst = true;
	app.tidy.scanHints = async (key) => {
		if (key === "sess_canon" && failFirst) {
			failFirst = false;
			throw new Error("sidecar temporarily unavailable");
		}
		return {
			session: key,
			sourceKind: "scan",
			scanYear: 2013,
			earliestPossibleYear: 1978,
			latestPossibleYear: 2013,
			multiEra: false,
			eraGroups: [{ key: "era_1983", label: "~1983", fromYear: 1983, toYear: 1983, year: 1983, precision: "about", summary: "Recovered clue", minnexItemIds: ["s1"] }],
			photoClues: [],
			hints: [],
		};
	};

	const room = mountScans(host, app);
	room.show(new URLSearchParams(), true);
	await flush(35);
	assert.match(host.innerHTML, /Could not load dating clues/);
	const retryBtn = host.querySelector('[data-act="retry-hints"][data-session="sess_canon"]');
	assert.ok(retryBtn, "Failed session must expose Try again button");
	click(retryBtn);
	await flush(35);
	assert.doesNotMatch(host.innerHTML, /Could not load dating clues/);
	assert.match(host.innerHTML, /Recovered clue/);
	room.destroy();
	host.remove();

	// Post-write clue reloads across 5 sessions stay strictly bounded by HINTS_AT_ONCE = 3.
	const host2 = document.createElement("div");
	body.append(host2);
	const { app: app2 } = makeFixtureApp();
	const fiveSessions = Array.from({ length: 5 }, (_, idx) => ({
		key: `sess_${idx}`,
		scannerKey: `Scanner ${idx}`,
		sourceKind: "scan",
		scannedAt: `2013-04-2${idx}T10:00:00`,
		photos: [{ minnexItemId: `p_${idx}`, displayName: `P${idx}.jpg`, date: null, people: [{ personId: "p1", name: "Nora Lind", born: "1978-11-12" }], unnamedFaces: 0 }],
	}));
	app2.tidy.scans = async () => ({
		counts: { scans: 5, notDated: 5, sessions: 5, undatedSessions: 5, waitingSessions: 5, waitingScans: 5, datedSessions: 0 },
		page: { total: 5, offset: 0, limit: 10 },
		sessions: fiveSessions,
	});
	let activeHints = 0;
	let peakHints = 0;
	const pending = [];
	app2.tidy.scanHints = (key) => {
		activeHints += 1;
		peakHints = Math.max(peakHints, activeHints);
		return new Promise((resolve) => {
			pending.push(() => {
				activeHints -= 1;
				resolve({ session: key, sourceKind: "scan", scanYear: 2013, multiEra: false, eraGroups: [], photoClues: [], hints: [] });
			});
		});
	};

	const room2 = mountScans(host2, app2);
	room2.show(new URLSearchParams(), true);
	await flush(20);
	while (pending.length > 0) pending.shift()();
	await flush(20);
	peakHints = 0;

	// Select 1 photo from each of the 5 sessions, open multi-photo modal via dock, and save in one batch.
	for (let idx = 0; idx < 5; idx += 1) {
		click(host2.querySelector(`[data-act="pick"][data-photo="p_${idx}"]`));
	}
	click(host2.querySelector('[data-act="dock-date"]'));
	click(host2.querySelector(".dm-save-primary"));
	await flush(25);
	assert.ok(peakHints <= 3, `Post-write scanHints concurrency must stay <= 3 (saw ${peakHints})`);
	while (pending.length > 0) {
		pending.shift()();
		await flush(5);
	}
	assert.ok(peakHints <= 3, `Peak scanHints concurrency after draining must stay <= 3 (saw ${peakHints})`);

	room2.destroy();
	host2.remove();
});

test("Modal focus trap/restoration, targeted DOM patching, rotation refresh stability, hidden person exclusion, and face overlay error retry", async () => {
	globalThis.window.innerWidth = 1440;
	globalThis.window.innerHeight = 900;
	const host = document.createElement("div");
	body.append(host);
	const { app } = makeFixtureApp();

	// Add a hidden person to /people index and serve fallback faces for m2 (which has no clue.faces).
	let failFallbackOnce = true;
	let serverQuarterTurnsS1 = 0;
	const origScans = app.tidy.scans;
	app.tidy.scans = async (opts) => {
		const data = await origScans(opts);
		data.sessions[0].photos[0].quarterTurns = serverQuarterTurnsS1;
		return data;
	};
	const origTurn = app.tidy.turn;
	app.tidy.turn = async (ids, dir) => {
		if (ids === "s1" || (Array.isArray(ids) && ids.includes("s1"))) {
			serverQuarterTurnsS1 = (((serverQuarterTurnsS1 + dir) % 4) + 4) % 4;
		}
		return origTurn(ids, dir);
	};
	const origGet = app.engine.client.get;
	app.engine.client.get = async (path) => {
		if (path.includes("/people")) {
			const res = await origGet(path);
			res.people.push({ id: "p_hidden", name: "Hidden Lind", born: "1975-01-01", photoCount: 99, hidden: true });
			return res;
		}
		if (path.includes("/minnex-items/m2/faces")) {
			if (failFallbackOnce) {
				failFallbackOnce = false;
				throw new Error("temporary face fetch error");
			}
			// Match exact production FacesOfItem owner wire shape ({ personId, by } without hidden).
			return {
				faces: [
					{ faceId: "f_hid", box: [0.25, 0.4, 0.14, 0.18], owner: { personId: "p_hidden", by: "user" }, attributes: { age: { est: 30 } } },
					{ faceId: "f_vis_unk", box: [0.65, 0.42, 0.15, 0.2], owner: null, attributes: { age: { est: 12.2 } } },
				],
				unnamed: ["f_vis_unk"],
			};
		}
		return origGet(path);
	};

	const room = mountScans(host, app);
	room.show(new URLSearchParams(), true);
	await flush(30);

	// 1. Focus enters dialog on open, traps Tab, preserves focus & <img> identity on setter patch, and restores opener focus on close.
	const opener = host.querySelector('[data-act="open-date"][data-photo="s1"]');
	opener.focus();
	assert.equal(document.activeElement, opener);
	click(opener);
	await flush(10);
	const dialog = host.querySelector(".dm-dialog");
	assert.ok(dialog && dialog.contains(document.activeElement), "Focus moves into Date Modal dialog on open");

	// Tab wrapping inside dialog: from last focusable -> first; Shift+Tab from first -> last.
	const focusables = [...dialog.querySelectorAll('button:not([disabled]), input:not([disabled]), [tabindex]:not([tabindex="-1"])')];
	assert.ok(focusables.length >= 4);
	focusables.at(-1).focus();
	const fwdTab = sendWindowKey("Tab", { shiftKey: false });
	assert.equal(fwdTab.defaultPrevented, true);
	assert.equal(document.activeElement, focusables[0]);
	const backTab = sendWindowKey("Tab", { shiftKey: true });
	assert.equal(backTab.defaultPrevented, true);
	assert.equal(document.activeElement, focusables.at(-1));

	// Targeted setter patch preserves [data-dm-img] node identity AND keeps keyboard focus on [data-age-step="1"].
	const imgBefore = host.querySelector("[data-dm-img]");
	const stepBtn = host.querySelector('[data-age-step="1"]');
	stepBtn.focus();
	click(stepBtn);
	await flush(5);
	assert.equal(host.querySelector("[data-dm-img]"), imgBefore, "Stepping age must patch only the setter, never rebuild photo <img>");
	assert.equal(document.activeElement?.getAttribute?.("data-age-step"), "1", "Focus stays on step button after setter patch");

	// 2. Hidden person is excluded from person search.
	click(host.querySelector('[data-act="toggle-person-search"]'));
	await flush(10);
	const searchInp = host.querySelector("[data-insp-name]");
	searchInp.value = "Lind";
	for (const fn of host.listeners.get("input") ?? []) await fn({ type: "input", target: searchInp });
	await flush(10);
	const searchHtml = host.querySelector("[data-insp-res]")?.innerHTML ?? "";
	assert.match(searchHtml, /Nora Lind/);
	assert.doesNotMatch(searchHtml, /Hidden Lind/, "Hidden person must never appear in Rough sort person search");

	// 3. Rotating s1 updates persisted quarterTurns & frame --ar, and background refresh returning quarterTurns: 1 does NOT double-rotate!
	click(host.querySelector('[data-act="modal-rot-r"]'));
	await flush(15);
	const arAfterRotate = host.querySelector("[data-dm-frame]")?.style.getPropertyValue("--ar");
	assert.equal(arAfterRotate, "0.7500", "Rotating 4:3 photo once updates frame aspect ratio to 3:4");
	await room.refresh();
	await flush(15);
	const arAfterRefresh = host.querySelector("[data-dm-frame]")?.style.getPropertyValue("--ar");
	assert.equal(arAfterRefresh, "0.7500", "Background refresh returning persisted quarterTurns=1 must keep 3:4 aspect ratio without double-rotating");

	// Closing modal restores focus to the card button that opened it (even after drawSession re-rendered it on rotate).
	sendWindowKey("Escape");
	assert.equal(host.querySelector('[data-modal="date"]'), null);
	assert.equal(document.activeElement?.getAttribute?.("data-act"), "open-date", "Closing Date Modal restores focus to live opener card");
	assert.equal(document.activeElement?.getAttribute?.("data-photo"), "s1");

	// 4. Fallback facesOfItem error renders Retry banner; clicking Retry loads visible unnamed face while strictly filtering hidden owner.
	click(host.querySelector('[data-act="open-date"][data-photo="m2"]'));
	await flush(25);
	assert.ok(host.querySelector(".dm-faces-err"), "Failed facesOfItem surfaces retryable error");
	click(host.querySelector('[data-act="retry-modal-faces"]'));
	await flush(25);
	assert.equal(host.querySelector(".dm-faces-err"), null);
	assert.ok(host.querySelector('[data-face-pick="f_vis_unk"]'), "Visible unnamed face renders after Retry");
	assert.equal(host.querySelector('[data-face-pick="f_hid"]'), null, "Hidden owner face must NEVER render from fallback facesOfItem");

	// 5. Clicking unknown pill text itself opens naming (zero nested buttons), exact hidden-person name never leaks, and Hide faces removes face buttons from Tab trap.
	const unkPillText = host.querySelector('[data-name-face="f_vis_unk"] span');
	assert.ok(unkPillText, "Unknown face pill wraps label inside clickable button");
	click(unkPillText);
	await flush(15);
	assert.ok(host.querySelector('[data-name-pop="f_vis_unk"]'), "Clicking unknown face pill label opens naming popover");
	const nameInput = host.querySelector('[data-name-picker] input.pp-q');
	nameInput.value = "Hidden Lind";
	for (const fn of nameInput.listeners.get("input") ?? []) fn({ type: "input", target: nameInput });
	await flush(10);
	assert.equal(host.querySelector('[data-name-picker] [data-pick="p_hidden"]'), null, "Exact hidden person name must never leak in Rough sort inline + Name picker");
	assert.equal(host.querySelector('[data-dm-faces] button button'), null, "Face controls must never nest interactive buttons");
	assert.equal(host.querySelector('[data-name-pop="f_vis_unk"]')?.closest("button"), null, "Naming popover must not be nested inside a button");
	click(host.querySelector('[data-act="toggle-faces"]'));
	await flush(5);
	const hiddenOverlay = host.querySelector("[data-dm-faces]");
	assert.equal(hiddenOverlay?.hidden, true, "Hide faces sets hidden attribute");
	assert.equal(hiddenOverlay?.getAttribute("aria-hidden"), "true");
	const dlgNow = host.querySelector(".dm-dialog");
	const firstVisBtn = dlgNow.querySelector("button:not([disabled])");
	firstVisBtn.focus();
	sendWindowKey("Tab", { shiftKey: true });
	assert.equal(hiddenOverlay.contains(document.activeElement), false, "Hidden face controls must never receive Tab focus");
	sendWindowKey("Escape");

	room.destroy();
	host.remove();
});

test("Multi-photo Apply honors consensusYear over saved/no-clue first photo, selection shortcuts/dock multi-rotate/left-rotate, and refresh evicts stale empty faces", async () => {
	globalThis.window.innerWidth = 1440;
	globalThis.window.innerHeight = 900;
	const host = document.createElement("div");
	body.append(host);
	const { app, writes, toasts } = makeFixtureApp();

	let snapUnnamed = 0;
	let snapClueFaces = [];
	const origScans = app.tidy.scans;
	app.tidy.scans = async (opts) => {
		const res = await origScans(opts);
		res.sessions[1].photos[1].unnamedFaces = snapUnnamed;
		return res;
	};
	const origHints = app.tidy.scanHints;
	app.tidy.scanHints = async (key, opts) => {
		const res = await origHints(key, opts);
		if (key === "sess_snap") {
			res.photoClues = [{ minnexItemId: "m2", faces: structuredClone(snapClueFaces) }];
		}
		return res;
	};

	const room = mountScans(host, app);
	room.show(new URLSearchParams(), true);
	await flush(30);

	// 1. Multi-photo Apply when first photo (s3) already has saved rough year 1979 and clue ~1980,
	//    plus undated s1 (~1980): Apply MUST adopt consensus 1980, NOT s3's saved 1979!
	click(host.querySelector('[data-act="status"][data-status="all"][data-session="sess_canon"]'));
	await flush(5);
	click(host.querySelector('[data-act="pick"][data-photo="s3"]'));
	click(host.querySelector('[data-act="pick"][data-photo="s1"]'));
	click(host.querySelector('[data-act="dock-date"]'));
	await flush(10);
	assert.match(host.querySelector(".dm-save-primary")?.textContent ?? "", /Save 1979 for 2 photos/, "Starts with s3 saved 1979 before Apply");
	click(host.querySelector("[data-apply-clue]"));
	await flush(5);
	assert.match(host.querySelector(".dm-save-primary")?.textContent ?? "", /Save Roughly 1980 for 2 photos/, "Apply switches multi-photo setter to consensus 1980");
	click(host.querySelector(".dm-save-primary"));
	await flush(20);
	assert.equal(writes.at(-1).op, "setAgeDate");
	assert.deepEqual(writes.at(-1).ids, ["s3", "s1"]);
	assert.equal(writes.at(-1).months, 24, "Saved 1980 via Nora age 2 yrs, not 1979");
	toasts.at(-1).undo();
	await flush(15);

	// 2. Multi-photo Apply when first photo (m2, no clue) precedes two photos with consensus 1980:
	click(host.querySelector('[data-act="pick"][data-photo="m2"]'));
	click(host.querySelector('[data-act="pick"][data-photo="s1"]'));
	click(host.querySelector('[data-act="pick"][data-photo="s3"]'));
	click(host.querySelector('[data-act="dock-date"]'));
	await flush(10);
	click(host.querySelector("[data-apply-clue]"));
	await flush(5);
	assert.match(host.querySelector(".dm-save-primary")?.textContent ?? "", /Save Roughly 1980 for 3 photos/, "Apply uses consensus 1980 even when first photo has no clue");
	sendWindowKey("Escape");
	click(host.querySelector('[data-act="clear-all-sel"]'));

	// 3. Cmd/Ctrl-click enters multi-select without opening Date Modal; Shift-click selects range; group Select all & dock multi-rotate work; left rotate reports direction.
	const card1Btn = host.querySelector('[data-act="open-date"][data-photo="s1"]');
	const ctrlEvent = { type: "click", target: card1Btn, shiftKey: false, ctrlKey: true, metaKey: false, detail: 1, button: 0, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; } };
	for (const fn of host.listeners.get("click") ?? []) await fn(ctrlEvent);
	assert.equal(host.querySelector('[data-modal="date"]'), null, "Ctrl-click selects without opening Date Modal");
	assert.match(host.querySelector("[data-dock]")?.textContent ?? "", /1 photo selected/);

	await click(host.querySelector('[data-act="pick"][data-photo="s3"]'), { shiftKey: true });
	assert.match(host.querySelector("[data-dock]")?.textContent ?? "", /3 photos selected/, "Shift-click range selects s1..s3");

	// Dock multi-rotate rotates all 3 selected photos right 90° with accurate toast.
	click(host.querySelector('[data-act="dock-rotate"]'));
	await flush(15);
	assert.equal(writes.at(-1).op, "turn");
	assert.deepEqual(writes.at(-1).ids, ["s1", "s2", "s3"]);
	assert.equal(writes.at(-1).dir, 1);
	assert.equal(toasts.at(-1).msg, "Rotated 3 photos right 90°.");

	// Group Select all toggles session selection off then on cleanly.
	click(host.querySelector('[data-act="toggle-group-sel"][data-session="sess_canon"]'));
	assert.equal(host.querySelector("[data-dock]").hidden, true);
	click(host.querySelector('[data-act="toggle-group-sel"][data-session="sess_canon"]'));
	assert.match(host.querySelector("[data-dock]")?.textContent ?? "", /3 photos selected/);
	click(host.querySelector('[data-act="clear-all-sel"]'));

	// Counter-clockwise modal Rotate left passes dir=-1 and reports "Rotated left 90°."
	click(host.querySelector('[data-act="open-date"][data-photo="s1"]'));
	await flush(10);
	click(host.querySelector('[data-act="modal-rot-l"]'));
	await flush(15);
	assert.equal(writes.at(-1).op, "turn");
	assert.equal(writes.at(-1).dir, -1);
	assert.equal(toasts.at(-1).msg, "Rotated left 90°.");
	sendWindowKey("Escape");

	// 4. Quiet refresh that raises unnamedFaces evicts stale empty clue.faces:[] and updates tile + reloads hints.
	assert.match(host.querySelector('[data-photo="m2"]')?.textContent ?? "", /No faces/);
	snapUnnamed = 1;
	snapClueFaces = [{ faceId: "f_new_1", copies: ["f_new_1"], box: [0.5, 0.4, 0.2, 0.2], personId: null, name: null, born: null, ageEst: 25, ageSd: 2.0, ageClass: "young_adult", ageTier2: true }];
	await room.refresh();
	await flush(30);
	assert.match(host.querySelector('[data-photo="m2"]')?.textContent ?? "", /1 unnamed face/, "Refresh evicts stale faces:[] and displays newly detected face count");

	// 5. Authoritative scan-hints faces:[] overrides earlier fallback facesOfItem boxes in open Date Modal.
	let resolveDelayedHints;
	const origGet2 = app.engine.client.get;
	app.engine.client.get = async (path) => {
		if (path.includes("/minnex-items/m1/faces")) {
			return { faces: [{ faceId: "f_stale_fb", box: [0.5, 0.5, 0.2, 0.2], owner: null, attributes: { age: { est: 22 } } }], unnamed: ["f_stale_fb"] };
		}
		return origGet2(path);
	};
	app.tidy.scanHints = (key) => {
		if (key === "sess_snap") return new Promise((resolve) => { resolveDelayedHints = resolve; });
		return origHints(key);
	};
	room.show(new URLSearchParams(), true);
	await flush(20);
	click(host.querySelector('[data-act="open-date"][data-photo="m1"]'));
	await flush(25);
	assert.ok(host.querySelector('[data-face-pick="f_stale_fb"]'), "Fallback overlay renders while scan-hints are still in flight");
	resolveDelayedHints({ session: "sess_snap", sourceKind: "manual", scanYear: 2026, multiEra: false, eraGroups: [], photoClues: [{ minnexItemId: "m1", faces: [] }], hints: [] });
	await flush(25);
	assert.equal(host.querySelector('[data-face-pick="f_stale_fb"]'), null, "Authoritative scan-hints faces:[] clears earlier fallback overlays");
	sendWindowKey("Escape");

	// 6. Photo viewer (.viewer) mounted over Date Modal suppresses all Date Modal shortcuts; ArrowRight on Dating mode tablist does not step photos; multi-photo step/jump and Compare close preserve focus inside .dm-dialog.
	click(host.querySelector('[data-act="pick"][data-photo="s1"]'));
	click(host.querySelector('[data-act="pick"][data-photo="s2"]'));
	click(host.querySelector('[data-act="dock-date"]'));
	await flush(10);
	const modeTab = host.querySelector('[role="tab"][data-insp-mode="age"]');
	modeTab.focus();
	sendWindowKey("ArrowRight", { target: modeTab });
	assert.match(host.querySelector('[data-modal="date"]')?.innerHTML ?? "", /Scan_01\.jpg/, "ArrowRight on mode tab must not hijack photo navigation");

	const nextBtn = host.querySelector('[data-modal-step="1"]');
	nextBtn.focus();
	click(nextBtn);
	await flush(5);
	assert.match(host.querySelector('[data-modal="date"]')?.innerHTML ?? "", /Scan_02\.jpg/);
	assert.ok(host.querySelector(".dm-dialog")?.contains(document.activeElement), "Multi-photo step keeps focus inside .dm-dialog");

	const fakeViewer = document.createElement("div");
	fakeViewer.className = "viewer pv";
	body.append(fakeViewer);
	const writesBeforeViewer = writes.length;
	sendWindowKey("Escape");
	sendWindowKey("Enter");
	sendWindowKey("ArrowLeft");
	assert.ok(host.querySelector('[data-modal="date"]'), "Escape while photo viewer is open must NOT close Date Modal underneath");
	assert.equal(writes.length, writesBeforeViewer, "Enter while photo viewer is open must NOT save Date Modal underneath");
	assert.match(host.querySelector('[data-modal="date"]')?.innerHTML ?? "", /Scan_02\.jpg/, "ArrowLeft while photo viewer is open must NOT step Date Modal underneath");
	fakeViewer.remove();

	// Opening and closing Compare modal while Date Modal is open returns focus into rebuilt Date Modal.
	click(host.querySelector('[data-act="clue"][data-clue="similar"]'));
	click(host.querySelector('[data-act="open-compare"]'));
	await flush(5);
	assert.ok(host.querySelector('[data-modal="compare"]'));
	click(host.querySelector('[data-act="close-compare"]'));
	await flush(5);
	assert.ok(host.querySelector(".dm-dialog")?.contains(document.activeElement), "Closing Compare restores focus into rebuilt Date Modal");

	room.destroy();
	host.remove();
});

test("Opening Rough sort with focusIds surfaces sent photos immediately at the top with Just sent pill and highlight even when buried behind 22+ older sessions", async () => {
	globalThis.window.innerWidth = 1440;
	globalThis.window.innerHeight = 900;
	const host = document.createElement("div");
	body.append(host);
	const { app } = makeFixtureApp();

	// Create 24 undated sessions (so session #23 is buried below TWO Show more pages at PAGE=10) plus 1 all-dated session #25.
	const allSessions = [];
	for (let i = 1; i <= 24; i += 1) {
		const isSent = i === 23;
		allSessions.push({
			key: `sess_${i}`,
			scannerKey: isSent ? "Added by you" : `Scanner ${i}`,
			sourceKind: isSent ? "manual" : "scan",
			scannedAt: isSent ? "2026-12-28T10:00:00" : `2012-01-${String(Math.min(28, i)).padStart(2, "0")}T10:00:00`,
			photos: isSent
				? [
					{ minnexItemId: "sent_a", displayName: "Sent_A.jpg", aspectRatio: 1.3333, quarterTurns: 0, manualOnly: true, date: null, people: [], unnamedFaces: 0 },
					{ minnexItemId: "sent_b", displayName: "Sent_B.jpg", aspectRatio: 1.3333, quarterTurns: 0, manualOnly: true, date: null, people: [], unnamedFaces: 0 },
				]
				: [
					{ minnexItemId: `old_${i}`, displayName: `Old_${i}.jpg`, aspectRatio: 1.3333, quarterTurns: 0, date: null, people: [], unnamedFaces: 0 },
				],
		});
	}
	const datedOnlySession = {
		key: "sess_dated_25",
		scannerKey: "Added by you",
		sourceKind: "manual",
		scannedAt: "2026-12-28T11:00:00",
		photos: [
			{ minnexItemId: "sent_dated_1", displayName: "AlreadyDated.jpg", aspectRatio: 1.3333, quarterTurns: 0, manualOnly: true, date: { kind: "rough", precision: "year", year: 2008 }, people: [], unnamedFaces: 0 },
		],
	};

	let simulateStaleMissing = false;
	app.tidy.scans = async ({ show = "undated", offset = 0, limit = 10 } = {}) => {
		const baseUndated = simulateStaleMissing ? allSessions.filter((s) => s.key !== "sess_23") : allSessions;
		const pool = show === "all"
			? [...baseUndated, datedOnlySession]
			: show === "dated"
				? [datedOnlySession]
				: baseUndated;
		const slice = pool.slice(offset, offset + limit);
		return {
			stale: simulateStaleMissing,
			counts: {
				scans: 26,
				notDated: 25,
				sessions: 25,
				undatedSessions: baseUndated.length,
				waitingSessions: baseUndated.length,
				waitingScans: 25,
				datedSessions: 1,
			},
			page: { total: pool.length, offset, limit },
			sessions: structuredClone(slice),
		};
	};
	app.tidy.scanHints = async (key) => ({
		session: key,
		sourceKind: key === "sess_23" || key === "sess_dated_25" ? "manual" : "scan",
		scanYear: 2026,
		multiEra: false,
		eraGroups: [],
		photoClues: [],
		hints: [],
	});

	const room = mountScans(host, app);
	room.show(new URLSearchParams("focus=sent_a,sent_b"), true);
	await flush(40);

	// 1. Session #23 (sent_a, sent_b) is pinned straight to index 0 at the VERY TOP — ZERO Show more clicks needed!
	const sections = host.querySelectorAll("section.sc-session");
	assert.equal(sections.length, 10, "keeps initial page compact at 10 sessions");
	assert.equal(sections[0].dataset.session, "sess_23", "sent photos' session is pinned to the very top");
	assert.equal(sections[0].dataset.focusedSession, "1");
	assert.equal(sections[0].querySelector('[data-testid="just-sent-pill"]')?.textContent, "Just sent");
	assert.equal(sections[0].querySelector('[data-photo="sent_a"]')?.dataset.focused, "1", "highlights focused photo sent_a");
	assert.equal(sections[0].querySelector('[data-photo="sent_b"]')?.dataset.focused, "1", "highlights focused photo sent_b");
	assert.ok(host.querySelector('[data-seg="show"][data-value="undated"].on'), "keeps Undated filter when all sent photos are undated");
	assert.ok(host.querySelector("[data-more-btn]"), "preserves Show more for remaining older sessions");

	// Clicking Show more reveals older buffered sessions without duplicating sess_23
	await click(host.querySelector("[data-more-btn]"));
	await flush(15);
	const afterMore = host.querySelectorAll("section.sc-session").map((s) => s.dataset.session);
	assert.equal(afterMore.filter((k) => k === "sess_23").length, 1, "pinned session never duplicates on Show more");
	assert.equal(afterMore.length, 20);

	// 2. Focusing a dated photo automatically switches filter to All and pins its session straight to the top!
	room.show(new URLSearchParams("focus=sent_dated_1"), false);
	await flush(40);
	const datedSections = host.querySelectorAll("section.sc-session");
	assert.equal(datedSections[0].dataset.session, "sess_dated_25", "dated focused session pins to the very top");
	assert.ok(datedSections[0].querySelector('[data-photo="sent_dated_1"][data-focused="1"]'), "dated focused photo is immediately visible and highlighted");
	assert.ok(host.querySelector('[data-seg="show"][data-value="all"].on'), "switches filter to All when a focused photo is dated");

	// 3. If the initial fetch was stale (newly-sent session still rebuilding), refresh() reloads and pins it to the top!
	simulateStaleMissing = true;
	room.show(new URLSearchParams("focus=sent_a"), false);
	await flush(40);
	assert.notEqual(host.querySelectorAll("section.sc-session")[0]?.dataset.session, "sess_23");
	simulateStaleMissing = false;
	await room.refresh();
	await flush(40);
	assert.equal(host.querySelectorAll("section.sc-session")[0]?.dataset.session, "sess_23", "reloads once stale snapshot clears and pins focused session to the top");

	room.destroy();
	host.remove();
});
