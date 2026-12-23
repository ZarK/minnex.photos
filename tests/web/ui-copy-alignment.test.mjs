import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

installDocument();
globalThis.addEventListener ??= () => {};
globalThis.removeEventListener ??= () => {};
globalThis.requestAnimationFrame ??= (fn) => setTimeout(fn, 0);
globalThis.cancelAnimationFrame ??= (id) => clearTimeout(id);
if (!document.head) {
	document.head = document.createElement("head");
	const baseAppend = document.head.append.bind(document.head);
	document.head.append = (...nodes) => {
		baseAppend(...nodes);
		for (const node of nodes) queueMicrotask(() => node?.onload?.());
	};
}
const ElementProto = Object.getPrototypeOf(document.createElement("form"));
if (!("elements" in ElementProto)) {
	Object.defineProperty(ElementProto, "elements", {
		configurable: true,
		get() {
			const map = {};
			for (const el of this.querySelectorAll("[name]")) map[el.getAttribute("name")] = el;
			return map;
		},
	});
}

const { openAddPhotos } = await import("../../apps/web/src/activity/add-photos.mjs");
const { mount: mountActivity } = await import("../../apps/web/src/activity/activity-page.mjs");
const { changeDays } = await import("../../apps/web/src/activity/model.mjs");
const { mount: mountIncoming } = await import("../../apps/web/src/incoming/incoming-page.mjs");
const { emptyHtml } = await import("../../apps/web/src/library/empty-state.mjs");
const { historyRows } = await import("../../apps/web/src/photo/rows-history.mjs");
const { sideHtml } = await import("../../apps/web/src/places/workout-parts.mjs");
const { buildInspectorHtml } = await import("../../apps/web/src/tidy/scans-inspector.mjs");
const { dayCardHtml, doneDayHtml } = await import("../../apps/web/src/tidy/when-cards.mjs");
const { timeFor } = await import("../../apps/web/src/tidy/time-any.mjs");

const stubClient = {
	get: async (path) => {
		if (path.includes("/jobs")) return { items: [], jobs: [] };
		if (path.includes("/imports")) return { imports: [] };
		if (path.includes("/folders")) return { folders: [] };
		if (path.includes("/changes")) return { changeSets: [], hasMore: false };
		if (path.includes("/works")) return { works: [] };
		if (path.includes("/browse")) return { path: "/", parent: null, separator: "/", folders: [] };
		return {};
	},
	post: async () => ({}),
	url: (path) => path,
};

const stubEvents = { on: () => () => {} };

function makeContext() {
	return {
		engine: {
			client: stubClient,
			events: stubEvents,
			intent: {
				settings: async () => ({ library: {} }),
			},
			items: {
				thumbnailUrl: (id) => `/thumb/${id}`,
			},
		},
		go: () => {},
		status: () => {},
		openPhoto: () => {},
		showPhotos: () => {},
	};
}

test("Activity, Incoming, empty Library, and import sheet all read Add to library", async () => {
	const actHost = document.createElement("div");
	document.body.append(actHost);
	mountActivity(actHost, makeContext());
	const actAdd = actHost.querySelector("[data-add]");
	assert.equal(actAdd?.textContent, "Add to library");
	assert.doesNotMatch(actHost.innerHTML, /Add photos/i);

	const incHost = document.createElement("div");
	document.body.append(incHost);
	const incoming = mountIncoming(incHost, makeContext());
	incoming.show({ params: new URLSearchParams() });
	await new Promise((resolve) => setTimeout(resolve, 20));
	const incAdd = incHost.querySelector("[data-add]");
	assert.equal(incAdd?.textContent, "Add to library");
	assert.doesNotMatch(incHost.innerHTML, /Add photos/i);

	assert.match(emptyHtml("empty"), /<button[^>]*data-add-photos>Add to library<\/button>/);
	assert.doesNotMatch(emptyHtml("empty"), /Add photos/i);

	openAddPhotos(makeContext());
	const modal = document.querySelector(".ap-sheet");
	assert.ok(modal, "import modal opens");
	assert.equal(modal.querySelector(".app-modal-title b")?.textContent, "Add to library");
	assert.equal(modal.querySelector(".app-modal-box")?.getAttribute("aria-label"), "Add to library");
	assert.equal(modal.querySelector("[data-start]")?.textContent, "Add to library");
	assert.doesNotMatch(modal.innerHTML, /Add photos/i);
	modal.remove();
});

test("Tidy, Workout, Activity summaries, and Photo history use Revert and never Put back, while change-set actions keep Undo", () => {
	const engine = { items: { thumbnailUrl: (id) => `/t/${id}` } };
	const whenCard = {
		data: { day: "2024-06-10", onlyTheDate: ["m1"], dateFromTheFile: [], setHere: ["m2"] },
		kind: "date",
		later: false,
		chosen: new Set(),
		hints: null,
		hintsState: "ready",
	};
	const whenHtml = dayCardHtml(engine, whenCard);
	assert.match(whenHtml, /data-act="putback">Revert<\/button>/);
	assert.doesNotMatch(whenHtml, /Put back/i);

	const doneHtml = doneDayHtml({ data: { day: "2024-06-10" }, done: { answered: { changeSetId: "cs1" } } }, "1 photo timed");
	assert.match(doneHtml, /data-act="undo">Undo<\/button>/);
	assert.doesNotMatch(doneHtml, /Put back/i);

	const scanCard = {
		session: { key: "s1", scannedAt: "2024-06-10T10:00:00Z", scannerKey: "Epson", sourceKind: "scan" },
		photos: [{ minnexItemId: "p1", date: { kind: "rough", precision: "year", year: 1995 }, people: [] }],
		hints: [],
		eraGroups: [],
		photoClues: new Map(),
	};
	const scanHtml = buildInspectorHtml({
		targets: [{ photo: scanCard.photos[0], card: scanCard, clue: null }],
		state: { mode: "date", dateSpan: "year", dateYear: 1995, dateRoughly: false },
		ctx: { turns: new Map(), person: () => null, thumbnail: () => "", thisYear: 2026, dismissedSimilar: new Set() },
	});
	assert.match(scanHtml, /data-revert-targets="p1">Clear saved date<\/button>/);
	assert.doesNotMatch(scanHtml, /Put back/i);

	const undatedScanHtml = buildInspectorHtml({
		targets: [{ photo: { minnexItemId: "p2", date: null, people: [] }, card: scanCard, clue: null }],
		state: { mode: "date", dateSpan: "about", dateYear: 1995, dateRoughly: true },
		ctx: { turns: new Map(), person: () => null, thumbnail: () => "", thisYear: 2026, dismissedSimilar: new Set() },
	});
	assert.doesNotMatch(undatedScanHtml, /data-revert-targets|Clear saved date|Revert saved date/i);

	const workoutHtml = sideHtml({ activity: { clockCorrections: [], numbers: { pointCount: 0 }, sourceCount: 1 }, along: [], dashed: [], moved: 2, leftOut: 0, thumb: () => "" });
	assert.match(workoutHtml, /data-act="put-back">Revert<\/button>/);
	assert.doesNotMatch(workoutHtml, /Put back/i);

	const days = changeDays([{ changeSetId: "c1", command: "putBack", origin: "user", label: "Reverted: Kept where the workout route puts it", createdAt: "2026-09-28T10:00:00Z", minnexItemCount: 1 }]);
	assert.equal(days[0].lines[0].text, "Reverted 1 workout");
	assert.doesNotMatch(days[0].lines[0].text, /Put back/i);

	const histHtml = historyRows([
		{ id: "h1", kind: "intent", canPutBack: true, at: "2026-09-28T10:00:00Z", text: "Title written: “Lake”" },
		{ id: "h2", kind: "identity", canPutBack: true, at: "2026-09-28T09:00:00Z", text: "Imported" },
	], 2, false);
	assert.equal([...histHtml.matchAll(/data-act="putback"[^>]*>Revert<\/button>/g)].length, 1);
	assert.doesNotMatch(histHtml, /Put back/i);
});

test("time-any sheet labels immediate post-apply change-set reversal as Undo and reports Undone", async () => {
	const statuses = [];
	let undoShouldFail = false;
	let undoCalls = 0;
	const ctx = {
		engine: {
			client: {
				post: async (path, body) => {
					if (path === "/intent/undo") {
						undoCalls += 1;
						if (undoShouldFail) throw new Error("network");
						return { revert: { reverted: 1 } };
					}
					if (path.startsWith("/intent/")) return { changeSetId: "cs-time-1" };
					return {};
				},
				get: async () => ({
					minnexItemId: "m1",
					values: { captureTimeLocal: "2024-06-10T10:00:00", captureTimeKind: "exact" },
					fileCopies: [],
				}),
			},
			items: {
				thumbnailUrl: (id) => `/t/${id}`,
				detail: async () => ({
					minnexItemId: "m1",
					values: { captureTimeLocal: "2024-06-10T10:00:00", captureTimeKind: "exact" },
					fileCopies: [],
				}),
			},
		},
		status: (message, undo) => statuses.push({ message, undo }),
	};

	const openPromise = timeFor(ctx, ["m1"], { surface: "photo_view" });
	await new Promise((resolve) => setTimeout(resolve, 20));
	const sheet = document.querySelector(".ta-sheet");
	assert.ok(sheet, "time-any sheet opens");
	sheet.querySelector('[name="d"]').value = "11/06/2024";
	sheet.querySelector('[name="h"]').value = "12:30";
	for (const listener of sheet.listeners.get("input") ?? []) listener({ type: "input", target: sheet.querySelector('[name="d"]') });
	await click(sheet.querySelector("[data-apply]"));
	await new Promise((resolve) => setTimeout(resolve, 20));

	const undoBtn = sheet.querySelector("[data-undo]");
	assert.equal(undoBtn?.textContent, "Undo");
	assert.doesNotMatch(sheet.innerHTML, /Put back/i);
	assert.equal(statuses.length, 1);

	undoShouldFail = true;
	await click(undoBtn);
	await new Promise((resolve) => setTimeout(resolve, 20));
	assert.equal(sheet.querySelector(".ta-done")?.textContent, "Nothing was undone. Try again.");
	assert.doesNotMatch(sheet.innerHTML, /Put back/i);

	undoShouldFail = false;
	await statuses[0].undo();
	assert.equal(undoCalls, 2);
	assert.equal(sheet.querySelector(".ta-done")?.textContent, "Undone.");
	assert.doesNotMatch(sheet.innerHTML, /Put back/i);

	await click(sheet.querySelector("[data-modal-close]"));
	await openPromise;
});

test("People empty state and Tidy/Workout status copy contain zero Add photos or Put back labels", () => {
	const peopleSrc = readFileSync(new URL("../../apps/web/src/people/everyone.mjs", import.meta.url), "utf8");
	assert.match(peopleSrc, /data-add-photos>Add to library<\/button>/);
	assert.doesNotMatch(peopleSrc, /Add photos/i);

	for (const rel of [
		"../../apps/web/src/places/workout-page.mjs",
		"../../apps/web/src/tidy/scans-room.mjs",
		"../../apps/web/src/tidy/when-room.mjs",
		"../../apps/web/src/tidy/where-room.mjs",
	]) {
		const src = readFileSync(new URL(rel, import.meta.url), "utf8");
		assert.doesNotMatch(src, /["'`][^"'`]*put back[^"'`]*["'`]/i, `${rel} must not contain user-facing Put back strings`);
	}

	for (const rel of [
		"../../apps/web/src/tidy/overview.mjs",
		"../../apps/web/src/tidy/scans-room.mjs",
		"../../apps/web/src/library/selection-bar.mjs",
		"../../apps/web/src/photo/rows-about.mjs",
		"../../apps/web/src/photo/details-actions.mjs",
	]) {
		const src = readFileSync(new URL(rel, import.meta.url), "utf8");
		assert.doesNotMatch(src, /Tidy → Scans|Mark as scan|\/tidy\/scans/, `${rel} must use Tidy → Rough sort and /tidy/rough-sort`);
	}
});
