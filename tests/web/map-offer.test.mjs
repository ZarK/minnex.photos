import assert from "node:assert/strict";
import test from "node:test";

import { installDocument } from "./mini-dom.mjs";
import { formatRegions, mountMapOffer, offerWords, sizeText } from "../../apps/web/src/library/map-offer.mjs";

/**
 * An engine that answers the status of the detailed map with `statuses` in turn (an Error is a failed read) and the
 * map archives with `archives` in turn, then with none; `asked` counts the requests of each path.
 */
function engineAnswering(statuses, archives = []) {
	const asked = { "/api/app/maps/detail": 0, "/api/app/maps/archives": 0 };
	globalThis.fetch = async (url) => {
		asked[url] += 1;
		const answer = url === "/api/app/maps/archives" ? (archives.shift() ?? { archives: [] }) : statuses.shift();
		if (answer instanceof Error) throw answer;
		return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => answer };
	};
	return asked;
}

const settled = () => new Promise((resolve) => setImmediate(resolve));
const status = (state, version) => ({ state, areas: 2, bytes: 1_000_000, done: 0, automatic: true, problem: null, version });

test("a new version of the detailed map gives the maps its archive, also from a download the line never saw", async () => {
	const body = installDocument();
	const asked = engineAnswering([status("none", 0), status("none", 0), status("none", 1), status("none", 1)]);
	const offer = mountMapOffer();
	body.append(offer.el);
	for (const expected of [0, 0, 1, 1]) {
		offer.refresh(true);
		await settled();
		assert.equal(asked["/api/app/maps/archives"], expected);
	}
	offer.stop();
});

test("a new version whose archives could not be read is read again at the next status", async () => {
	const body = installDocument();
	const asked = engineAnswering([status("none", 1), status("none", 1), status("none", 1)], [new TypeError("Failed to fetch")]);
	const offer = mountMapOffer();
	body.append(offer.el);
	for (const expected of [1, 2, 2]) {
		offer.refresh(true);
		await settled();
		assert.equal(asked["/api/app/maps/archives"], expected);
	}
	offer.stop();
});

test("a newer version that arrives while the archives are read is read too once that read ends", async () => {
	const body = installDocument();
	const statuses = [status("none", 1), status("none", 2), status("none", 2)];
	const reads = [];
	globalThis.fetch = async (url) => {
		const archives = url === "/api/app/maps/archives";
		if (archives) await new Promise((resolve) => reads.push(resolve));
		const answer = archives ? { archives: [] } : statuses.shift();
		return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => answer };
	};
	const offer = mountMapOffer();
	body.append(offer.el);
	offer.refresh(true);
	await settled();
	assert.equal(reads.length, 1, "the first version starts a read of the archives");
	offer.refresh(true);
	await settled();
	assert.equal(reads.length, 1, "a newer version waits for the read under way");
	reads[0]();
	await settled();
	assert.equal(reads.length, 2, "the newer version is read once the first read ends, with no further status");
	reads[1]();
	await settled();
	offer.refresh(true);
	await settled();
	assert.equal(reads.length, 2, "the newer version counts as given");
	offer.stop();
});

test("a status read that fails while the map downloads does not stop the line from asking again", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const body = installDocument();
	const asked = engineAnswering([status("downloading", 0), new TypeError("Failed to fetch"), status("downloading", 0), status("none", 1)]);
	const offer = mountMapOffer();
	body.append(offer.el);
	offer.refresh(true);
	await settled();
	for (const expected of [2, 3, 4]) {
		t.mock.timers.tick(2000);
		await settled();
		assert.equal(asked["/api/app/maps/detail"], expected, "the line asks again in a while");
	}
	assert.equal(asked["/api/app/maps/archives"], 1, "the download that ended gives the maps its archive");
	t.mock.timers.tick(2000);
	await settled();
	assert.equal(asked["/api/app/maps/detail"], 4, "once the work is done the line stops asking");
	offer.stop();
});

test("the offer of a street map formats named regions or area counts cleanly, omitting size when unknown", () => {
	assert.equal(formatRegions([]), "");
	assert.equal(formatRegions(["Italy"]), "Italy");
	assert.equal(formatRegions(["Italy", "Spain"]), "Italy and Spain");
	assert.equal(formatRegions(["Italy", "Spain", "France"]), "Italy, Spain, and France");
	assert.equal(formatRegions(["Italy", "Spain", "France", "Germany"]), "Italy, Spain, and 2 more");

	const named = offerWords({ state: "offer", areas: 4, bytes: 41_000_000, done: 0, automatic: false, problem: null, regions: ["Italy", "Spain"] });
	assert.equal(named.kind, "offer");
	assert.equal(named.title, "Street map available for Italy and Spain");
	assert.equal(named.body, "Downloads regional street tiles (~40 km grid) from Protomaps.");
	assert.deepEqual(named.acts, [{ act: "download", label: "Download 41 MB" }, { act: "decline", label: "Not now" }]);

	const unsized = offerWords({ state: "offer", areas: 5, bytes: 0, done: 0, automatic: false, problem: null });
	assert.equal(unsized.kind, "offer");
	assert.equal(unsized.title, "Street map available for 5 photo areas");
	assert.deepEqual(unsized.acts, [{ act: "download", label: "Download" }, { act: "decline", label: "Not now" }]);
	assert.equal(offerWords({ state: "offer", areas: 1, bytes: 0, done: 0 }).title, "Street map available for 1 photo area");
});

test("a download shows clean copy with region names and progress; a failure says why with Retry, and the rest says nothing", () => {
	assert.equal(offerWords({ state: "downloading", areas: 5, bytes: 0, done: 0 }).title, "Downloading street map…");
	const dl = offerWords({ state: "downloading", areas: 5, bytes: 41_000_000, done: 2_600_000, regions: ["Italy", "Spain"] });
	assert.equal(dl.title, "Downloading street map (Italy, Spain): 2.6 MB of 41 MB");
	assert.equal(dl.percent, 6);
	const failed = offerWords({ state: "failed", areas: 5, bytes: 0, done: 0, problem: "The map server answered 503." });
	assert.equal(failed.title, "Street map download failed");
	assert.equal(failed.body, "The map server answered 503.");
	assert.deepEqual(failed.acts, [{ act: "download", label: "Retry" }]);
	for (const state of ["none", "checking", "off"]) assert.equal(offerWords({ state, areas: 0, bytes: 0, done: 0 }).kind, "hidden", state);
});

test("clicking Download on an unsized offer transitions directly to downloading rail card with progress bar", async () => {
	const body = installDocument();
	const calls = [];
	globalThis.fetch = async (url, init) => {
		calls.push([init?.method ?? "GET", url]);
		const answer = url === "/api/app/maps/detail/download"
			? { state: "downloading", areas: 3, bytes: 0, done: 0, automatic: false, problem: null, version: 0, regions: ["Italy"] }
			: { state: "offer", areas: 3, bytes: 0, done: 0, automatic: false, problem: null, version: 0, regions: ["Italy"] };
		return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => answer };
	};
	const offer = mountMapOffer();
	body.append(offer.el);
	offer.refresh(true);
	await settled();
	assert.equal(offer.el.hidden, false);
	const downloadButton = offer.el.querySelector('[data-map-offer="download"]');
	assert.equal(downloadButton.textContent, "Download");
	assert.match(offer.el.querySelector(".rd-head b").textContent, /Street map available for Italy/);
	assert.doesNotMatch(offer.el.textContent, /0\s*(bytes|B)\b/i);
	assert.deepEqual(calls, [["GET", "/api/app/maps/detail"]]);

	for (const listener of offer.el.listeners.get("click") ?? []) listener({ target: { closest: () => downloadButton } });
	await settled();
	assert.deepEqual(calls, [["GET", "/api/app/maps/detail"], ["POST", "/api/app/maps/detail/download"]]);
	assert.equal(offer.el.hidden, false);
	assert.equal(offer.el.querySelector(".rd-head b").textContent, "Downloading street map (Italy)…");
	assert.ok(offer.el.querySelector("progress.rd-bar"), "downloading rail card renders progress bar");
	offer.stop();
});

test("mapOffer mounts inside left rail .rail-downloads and stacks cleanly alongside packDownloads without shifting Library", async () => {
	const body = installDocument();
	globalThis.window ??= { addEventListener() {}, removeEventListener() {} };
	globalThis.addEventListener ??= () => {};
	globalThis.removeEventListener ??= () => {};
	globalThis.innerWidth = 1440;
	const { mountShell } = await import("../../apps/web/src/shell/shell.mjs");
	const nav = document.createElement("nav");
	const tabbar = document.createElement("nav");
	const topbar = document.createElement("header");
	const railDownloads = document.createElement("div");
	railDownloads.className = "rail-downloads";
	railDownloads.hidden = true;
	body.append(nav, tabbar, topbar, railDownloads);

	let packListener = null;
	let packSnapshot = { state: "idle" };
	const fakePackDownloads = {
		getSnapshot: () => packSnapshot,
		subscribe: (fn) => {
			packListener = fn;
			return () => { packListener = null; };
		},
	};
	const fakeLibrary = {
		state: { groupBy: "date", sort: "new", direction: null, layout: "days", target: 176, stackLevel: "bursts", search: null },
		activeFilters: 0,
		refresh() {},
	};

	let shell;
	const offer = mountMapOffer({ onVisibilityChange: () => shell?.renderDownloads() });
	shell = mountShell({ nav, tabbar, topbar, railDownloads }, fakeLibrary, {
		onGo: () => {},
		packDownloads: fakePackDownloads,
		mapOffer: offer,
	});

	assert.equal(railDownloads.hidden, true, "rail-downloads hidden when both packDownloads and mapOffer are hidden");

	// Show mapOffer alone -> rail-downloads becomes visible.
	engineAnswering([{ state: "offer", areas: 2, bytes: 12_000_000, done: 0, automatic: false, problem: null, version: 0, regions: ["Spain"] }]);
	offer.refresh(true);
	await settled();
	assert.equal(offer.el.hidden, false);
	assert.equal(railDownloads.hidden, false, "rail-downloads becomes visible when mapOffer shows");

	// Show packDownloads too -> both cards stack inside railDownloads.
	packSnapshot = {
		state: "downloading",
		coreState: "ready",
		packsDone: 1,
		packsTotal: 2,
		packsInstalling: 1,
		packsFailed: 0,
		bytesDone: 500_000_000,
		bytesTotal: 1_000_000_000,
		percent: 50,
		activePacks: [{ id: "face", label: "Face recognition", phase: "downloading", percent: 50 }],
		failedPacks: [],
	};
	packListener(packSnapshot);
	assert.ok(railDownloads.querySelector('[data-testid="rail-downloads-card"]'), "packDownloads card is present");
	assert.ok(railDownloads.querySelector('[data-testid="map-offer"] .rd-card'), "mapOffer card stays mounted alongside packDownloads");
	assert.equal(railDownloads.hidden, false);

	// Hide packDownloads -> rail-downloads stays visible because mapOffer is still shown.
	packSnapshot = { state: "idle" };
	packListener(packSnapshot);
	assert.equal(railDownloads.hidden, false, "rail-downloads stays visible while mapOffer is visible");

	// Hide mapOffer -> rail-downloads hides cleanly.
	engineAnswering([{ state: "none", areas: 0, bytes: 0, done: 0, automatic: false, problem: null, version: 0 }]);
	offer.refresh(true);
	await settled();
	assert.equal(offer.el.hidden, true);
	assert.equal(railDownloads.hidden, true, "rail-downloads hides when both cards are hidden");
	offer.stop();
});

test("sizes read as people read them", () => {
	assert.deepEqual([sizeText(512), sizeText(820_000), sizeText(48_300_000), sizeText(1_234_000_000)], ["512 bytes", "820 KB", "48 MB", "1.2 GB"]);
	assert.equal(sizeText(0), "0 bytes", "a download that has not begun says so");
});
