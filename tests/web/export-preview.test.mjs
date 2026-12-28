import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

// The Calm Export Preview on a small document: flat typographic summary line (no 4-box stat cards), quiet inline
// filter links (All, Already there, Skipped), hairline folder and file tree with expandable "From ..." source path
// details, lazy scroll loading, sort, find, phone layout, sticky pin, 404 recompute, refusal + Back, and abort.
const body = installDocument();

const { EngineError } = await import("../../apps/web/src/engine/client.mjs");
const { createExports } = await import("../../apps/web/src/engine/exports.mjs");
const { openExportSheet } = await import("../../apps/web/src/library/export-sheet.mjs");

/** Lets the reads answer. */
async function settle() {
	for (let round = 0; round < 8; round++) await new Promise((resolve) => setImmediate(resolve));
}

/** An IntersectionObserver the test moves: `come(el)` brings an element into view, `go(el)` takes it out. */
class FakeObserver {
	static made = [];
	constructor(callback, options) {
		this.callback = callback;
		this.options = options;
		this.watched = new Set();
		FakeObserver.made.push(this);
	}
	observe(el) { this.watched.add(el); }
	unobserve(el) { this.watched.delete(el); }
	disconnect() { this.watched.clear(); }
	come(el) { this.callback([{ target: el, isIntersecting: true }]); }
	go(el) { this.callback([{ target: el, isIntersecting: false }]); }
	static watching(el) { return FakeObserver.made.find((observer) => observer.watched.has(el)); }
}
globalThis.IntersectionObserver = FakeObserver;

const KINDS = ["JPEG", "HEIC", "RAW", "Video", "Other"];
function kindOf(name) {
	const extension = name.slice(name.lastIndexOf(".") + 1).toLowerCase();
	if (["jpg", "jpeg", "jpe"].includes(extension)) return "JPEG";
	if (["heic", "heif"].includes(extension)) return "HEIC";
	if (["arw", "cr2", "cr3", "nef", "dng", "raf", "orf", "rw2"].includes(extension)) return "RAW";
	if (["mov", "mp4", "webm", "avi", "mkv", "m4v"].includes(extension)) return "Video";
	return "Other";
}

/** The rows of a list of files: folder and name from the path, the size given. */
function rowsOf(files) {
	return files.map(({ path, bytes, pair = null, minnexItemId, seq = 0, role }, at) => {
		const slash = path.lastIndexOf("/");
		return { minnexItemId: minnexItemId ?? `minnex_item_${at}`, role: role ?? (seq === 0 ? "visual" : "pair"), folder: slash < 0 ? "" : path.slice(0, slash), name: path.slice(slash + 1), bytes, seq, kind: kindOf(path), pair };
	});
}

/** The files of a corpus manifest. */
function manifest(corpus) {
	const json = JSON.parse(readFileSync(new URL(`../../testdata/manifests/${corpus}.manifest.json`, import.meta.url), "utf8"));
	return rowsOf((Array.isArray(json) ? json : json.items).map((item) => ({ path: item.relative_path, bytes: item.byte_size })));
}

const parentOf = (path) => (path.includes("/") ? path.slice(0, path.lastIndexOf("/")) : "");
const under = (folder, path) => path === "" || folder === path || folder.startsWith(`${path}/`);
const order = (sort) => (a, b) => (sort === "size" ? b.bytes - a.bytes : 0) || (a.name.toLowerCase() < b.name.toLowerCase() ? -1 : a.name.toLowerCase() > b.name.toLowerCase() ? 1 : 0);
const countOf = (rows) => ({ photos: new Set(rows.map((row) => row.minnexItemId)).size, files: rows.length, bytes: rows.reduce((sum, row) => sum + row.bytes, 0) });
const page = (list, params, limit = 200) => {
	const offset = Number(params.get("offset") ?? 0);
	const size = Number(params.get("limit") ?? limit);
	return { slice: list.slice(offset, offset + size), page: { limit: size, offset, total: list.length } };
};

/**
 * An engine whose preview answers are made from `rows`. `over` adds to the preview's answer; `fail` answers a read
 * with an error instead; `hold` keeps the answer of a read until the test lets it go.
 */
function fakeEngine(rows, { over = {}, groupsOf = {}, leftOutRows = [], details = {}, fail = () => null, hold = () => false, refuse = null } = {}) {
	const sent = [];
	const held = [];
	let made = 0;
	const folders = new Set([""]);
	for (const row of rows) for (let path = row.folder; ; path = parentOf(path)) {
		folders.add(path);
		if (path === "") break;
	}
	const answerOf = (settings) => {
		made++;
		const count = countOf(rows);
		return {
			previewId: `preview_${made}`,
			items: count.photos,
			photos: count.photos,
			files: count.files,
			bytes: count.bytes,
			folder: settings.folder,
			kinds: KINDS.map((kind) => ({ kind, files: rows.filter((row) => row.kind === kind).length })).filter((entry) => entry.files > 0),
			pairs: { live: 0, rawJpeg: 0 },
			alreadyThere: { files: 0, bytes: 0, folders: 0 },
			leftOut: { photos: 0, bytes: 0, folders: 0 },
			space: { drive: "D:", needed: count.bytes, free: 412e9 },
			tree: { folders: [...folders].filter((path) => path !== "" && parentOf(path) === "").length, foldersWithFiles: new Set(rows.map((row) => row.folder)).size },
			page: { limit: 500, offset: 0, total: rows.length },
			rows: rows.slice(0, 500),
			...over,
		};
	};
	const readOf = (read, params) => {
		const sort = params.get("sort") ?? "name";
		if (read === "folder") {
			const path = params.get("path") ?? "";
			const subs = [...folders].filter((folder) => folder !== "" && parentOf(folder) === path).map((folder) => ({ name: folder.slice(folder.lastIndexOf("/") + 1), path: folder, ...countOf(rows.filter((row) => under(row.folder, folder))) })).sort(order(sort));
			const { slice, page: at } = page(subs, params);
			return { path, ...countOf(rows.filter((row) => under(row.folder, path))), filesHere: rows.filter((row) => row.folder === path).length, page: at, folders: slice };
		}
		if (read === "files") {
			let list = params.has("folder") ? rows.filter((row) => row.folder === params.get("folder")) : rows;
			const find = params.get("find");
			if (find) list = list.filter((row) => `${row.folder}/${row.name}`.toLowerCase().includes(find.toLowerCase()));
			if (params.has("sort")) list = [...list].sort(order(sort));
			const { slice, page: at } = page(list, params, 500);
			return { page: at, rows: slice };
		}
		if (read === "groups") {
			const find = params.get("find");
			if (params.get("set")) return { ...groupsOf[params.get("set")], page: { limit: 200, offset: 0, total: groupsOf[params.get("set")].groups.length } };
			const found = rows.filter((row) => `${row.folder}/${row.name}`.toLowerCase().includes(find.toLowerCase()));
			const groups = [...new Set(found.map((row) => row.folder))].sort().map((path) => ({ path, ...countOf(found.filter((row) => row.folder === path)) }));
			const { slice, page: at } = page(groups, params);
			return { files: found.length, photos: countOf(found).photos, folders: groups.length, page: at, groups: slice };
		}
		if (read === "left-out") return { page: { limit: 200, offset: 0, total: leftOutRows.length }, rows: leftOutRows };
		if (read === "file") return details[`${params.get("minnexItemId")}:${params.get("seq")}`];
		throw new Error(`Nothing at ${read}`);
	};
	const answer = async (call, make) => {
		const problem = fail(call);
		if (hold(call)) await new Promise((resolve) => held.push(resolve));
		if (problem) throw problem;
		return make();
	};
	const client = {
		async get(path, options = {}) {
			const call = { method: "GET", path, signal: options.signal };
			sent.push(call);
			if (path === "/exports/targets") return { targets: [] };
			if (path.startsWith("/host/folders")) return { path: null, folders: [], systemChooser: false };
			const url = new URL(path, "http://engine");
			const [, , , , read] = url.pathname.split("/");
			return answer(call, () => readOf(read, url.searchParams));
		},
		async post(path, settings, options = {}) {
			const call = { method: "POST", path, body: settings, signal: options.signal };
			sent.push(call);
			if (path === "/exports") return { jobId: "job_export", items: 1, files: 1, bytes: 1 };
			if (path === "/exports/preview") {
				if (refuse) throw refuse;
				return answer(call, () => answerOf(settings));
			}
			throw new Error(`Nothing at ${path}`);
		},
	};
	return { sent, held, engine: { client, exports: createExports(client) } };
}

const sheetEl = () => body.querySelectorAll(".app-modal.exp-sheet").at(-1) ?? null;
const reads = (sent, read) => sent.filter((call) => call.method === "GET" && call.path.includes(`/${read}?`)).map((call) => new URL(call.path, "http://engine").searchParams);
const rendered = [];

/** Opens the sheet, types a folder and presses Preview. */
async function openPreview(engine, folder = "D:\\Export\\Autumn and winter") {
	openExportSheet({ scope: { view: {} }, count: 2, engine });
	const sheet = sheetEl();
	const input = sheet.querySelector('input[name="folder"]');
	input.value = folder;
	for (const listener of input.listeners.get("input") ?? []) listener({ type: "input", target: input });
	await click(sheet.querySelector("[data-preview]"));
	return sheet;
}

async function settled(sheet) {
	await settle();
	rendered.push(sheet.outerHTML);
	return sheet;
}

function close(sheet) {
	click(sheet.querySelector(".app-modal-x"));
}

function typeFind(sheet, text) {
	const input = sheet.querySelector('input[name="find"]');
	input.value = text;
	for (const listener of input.listeners.get("input") ?? []) listener({ type: "input", target: input });
}

const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const standard = manifest("standard");
const retrieval = manifest("retrieval");

test("Preview shows the wait line, flat typographic summary, quiet filter links, and Start export footer", async () => {
	const { held, engine } = fakeEngine(standard, { hold: (call) => call.path === "/exports/preview" });
	const sheet = await openPreview(engine);
	assert.ok(sheet.querySelector("[data-preview-wait]"), "the wait line shows while it is computed");
	assert.equal(sheet.querySelector("form").hidden, true, "the form is hidden");
	assert.ok(sheet.classList.contains("wide") && !sheet.classList.contains("narrow"), "the sheet is wide");
	assert.equal(sheet.querySelector(".app-modal-title span").textContent, "Preview");
	assert.deepEqual(sheet.querySelectorAll(".app-modal-foot .btn").map((button) => button.textContent), ["Cancel", "Back", "Start export"]);
	for (const go of held) go();
	await settled(sheet);
	assert.equal(sheet.querySelector("[data-preview-totals]").textContent, "32 photos · 32 files · 21 MB of 412 GB free");
	assert.match(sheet.querySelector(".xp-to").innerHTML, /To <b>D:\\Export\\Autumn and winter<\/b>/);
	assert.equal(sheet.querySelector(".xp-facts"), null, "no stat grid or boxed fact rows");
	const filters = sheet.querySelectorAll(".xp-filter");
	assert.deepEqual(filters.map((btn) => btn.textContent), ["All (17 folders)", "Already there (0)", "Skipped (0)"]);
	assert.equal(filters[0].classList.contains("is-active"), true);
	assert.equal(filters[1].disabled, true);
	assert.equal(filters[2].disabled, true);
	close(sheet);
});

test("flat typographic summary shows photos, files + XMP sidecars, free space, already in folder, and skipped", async () => {
	const withSidecars = fakeEngine(standard, {
		over: {
			photos: 148,
			files: 324,
			bytes: 1.42e9,
			kinds: [{ kind: "JPEG", files: 140 }, { kind: "HEIC", files: 22 }, { kind: "XMP", files: 162 }],
			alreadyThere: { files: 4, bytes: 32e6, folders: 1 },
			leftOut: { photos: 1, bytes: 0, folders: 1 },
			space: { drive: "/", needed: 1.388e9, free: 184e9 },
		},
	});
	const sheet = await settled(await openPreview(withSidecars.engine, "/Volumes/Archive/Export"));
	assert.equal(
		sheet.querySelector("[data-preview-totals]").textContent,
		"148 photos (162 files + 162 XMP sidecars) · 1.4 GB (1.4 GB new, 184 GB free) · 4 already in folder · 1 skipped (damaged)",
	);
	assert.equal(sheet.querySelector(".xp-meta-line").textContent, "140 JPEG · 22 HEIC");
	assert.equal(sheet.querySelector('[data-set="alreadyThere"]').disabled, false);
	assert.equal(sheet.querySelector('[data-set="alreadyThere"]').textContent, "Already there (4)");
	assert.equal(sheet.querySelector('[data-set="leftOut"]').disabled, false);
	assert.equal(sheet.querySelector('[data-set="leftOut"]').textContent, "Skipped (1)");
	close(sheet);

	const noFreeSpace = fakeEngine(standard, { over: { space: { drive: null, needed: 17e6, free: null } } });
	const plainSheet = await settled(await openPreview(noFreeSpace.engine));
	assert.equal(plainSheet.querySelector("[data-preview-totals]").textContent, "32 photos · 32 files · 21 MB");
	close(plainSheet);
});

test("a preview of few files is drawn as a full tree from its first answer", async () => {
	const { sent, engine } = fakeEngine([...standard, ...rowsOf([{ path: "a<b>.jpg", bytes: 2048, minnexItemId: "minnex_item_root" }])]);
	const sheet = await settled(await openPreview(engine));
	assert.equal(reads(sent, "folder").length + reads(sent, "files").length, 0, "no further read");
	assert.match(sheet.querySelector(".xp-crumbs").textContent, /18 folders, all open$/);
	assert.deepEqual(sheet.querySelectorAll('.xp-head [role="columnheader"]').map((el) => el.textContent), ["Destination", "Photos", "Files", "Size"]);
	const animated = sheet.querySelector('[data-folder="photos/wikimedia_commons/animated"]');
	assert.deepEqual(animated.querySelectorAll(".num").map((cell) => cell.textContent).slice(0, 2), ["5", "5"]);
	const gif = sheet.querySelectorAll(".xp-file").find((row) => row.textContent.includes("loading_16px.gif"));
	assert.match(gif.textContent, /673 B/);
	const root = sheet.querySelectorAll(".xp-file").find((row) => row.querySelector(".xp-note")?.textContent === "directly in the export folder");
	assert.ok(root, "a file of the export folder says so");
	assert.match(root.innerHTML, /a&lt;b&gt;\.jpg/, "its name is escaped");
	close(sheet);
});

test("a large preview opens one level at a time and reads the files of a folder as the list scrolls", async () => {
	const { sent, engine } = fakeEngine(retrieval);
	const sheet = await settled(await openPreview(engine));
	assert.deepEqual([...reads(sent, "folder")[0].entries()].find(([name]) => name === "path"), ["path", ""], "the first read is the export folder");
	for (const path of ["photos", "photos/inria_holidays", "photos/inria_holidays/holidays"]) {
		await click(sheet.querySelector(`[data-folder="${path}"]`));
		await settled(sheet);
		assert.ok(reads(sent, "folder").some((params) => params.get("path") === path), `${path} is read`);
	}
	const count = () => sheet.querySelector(".xp-count")?.textContent;
	assert.equal(count(), "Showing 200 of 1,491 files in this folder. Scroll to load more.");
	assert.match(sheet.querySelector(".xp-crumbs").textContent, /Export folder›photos›inria_holidays›holidays/);
	const last = () => sheet.querySelector('[data-more="files:photos/inria_holidays/holidays"]');
	FakeObserver.watching(last()).come(last());
	await settled(sheet);
	assert.ok(reads(sent, "files").some((params) => params.get("offset") === "200" && params.get("folder") === "photos/inria_holidays/holidays"));
	assert.equal(count(), "Showing 400 of 1,491 files in this folder. Scroll to load more.");
	while (last()) {
		FakeObserver.watching(last()).come(last());
		await settle();
	}
	assert.equal(count(), undefined, "no count line once all are drawn");
	assert.equal(sheet.querySelectorAll(".xp-file").length, 1_491);
	close(sheet);
});

test("Size sorts every open level again", async () => {
	const { sent, engine } = fakeEngine(retrieval);
	const sheet = await settled(await openPreview(engine));
	await click(sheet.querySelector('[data-folder="photos"]'));
	await settled(sheet);
	const before = sent.length;
	await click(sheet.querySelector('[data-sort="size"]'));
	await settled(sheet);
	assert.equal(sheet.querySelector('[data-sort="size"]').getAttribute("aria-pressed"), "true");
	assert.equal(sheet.querySelector('[data-sort="name"]').getAttribute("aria-pressed"), "false");
	const again = sent.slice(before).map((call) => new URL(call.path, "http://engine").searchParams);
	assert.deepEqual(again.filter((params) => params.has("path")).map((params) => [params.get("path"), params.get("sort")]), [["", "size"], ["photos", "size"]]);
	const sizes = sheet.querySelectorAll('.xp-folder[aria-level="1"]').map((row) => row.getAttribute("data-folder"));
	assert.ok(sizes.length > 0);
	close(sheet);
});

test("find reads the groups once, shows where the files go with the match marked, and × brings the tree back", async () => {
	const { sent, engine } = fakeEngine(retrieval);
	const sheet = await settled(await openPreview(engine));
	await click(sheet.querySelector('[data-folder="photos"]'));
	await settled(sheet);
	typeFind(sheet, "1");
	typeFind(sheet, "10");
	typeFind(sheet, "100");
	assert.equal(reads(sent, "groups").length, 0, "nothing is read before 250 ms");
	await wait(300);
	await settled(sheet);
	assert.deepEqual(reads(sent, "groups").map((params) => params.get("find")), ["100"]);
	const found = retrieval.filter((row) => `${row.folder}/${row.name}`.includes("100"));
	const folders = new Set(found.map((row) => row.folder)).size;
	assert.equal(sheet.querySelector(".xp-found").textContent, `${found.length} files in ${folders} folders`);
	assert.equal(sheet.querySelector('.xp-tree[role="treegrid"]').getAttribute("aria-label"), "Where the files found go");
	const group = sheet.querySelector("[data-group]");
	await click(group);
	await settled(sheet);
	const read = reads(sent, "files").at(-1);
	assert.equal(read.get("find"), "100");
	assert.equal(read.get("folder"), group.getAttribute("data-group"));
	assert.match(sheet.querySelector(".xp-file").innerHTML, /<mark>100<\/mark>/);
	await click(sheet.querySelector(".xp-clear"));
	await settled(sheet);
	assert.equal(sheet.querySelector('.xp-tree[role="treegrid"]').getAttribute("aria-label"), "Folders of the export");
	assert.equal(sheet.querySelector('[data-folder="photos"]').getAttribute("aria-expanded"), "true", "the tree is as it was");
	assert.equal(sheet.querySelector(".xp-found").textContent, "");
	close(sheet);
});

test("quiet inline Skipped filter opens left-out photos by folder with reason, and All filter returns to the tree", async () => {
	const { sent, engine } = fakeEngine(standard, {
		over: { leftOut: { photos: 1, bytes: 0, folders: 1 } },
		groupsOf: { leftOut: { files: 0, photos: 1, folders: 1, groups: [{ path: "photos/coco_2017/val2017", files: 0, photos: 1, bytes: 0 }] } },
		leftOutRows: [{ minnexItemId: "minnex_item_gone", name: "000000000139.jpg", bytes: 0, problem: "empty" }],
	});
	const sheet = await settled(await openPreview(engine));
	await click(sheet.querySelector('[data-set="leftOut"]'));
	await settled(sheet);
	assert.equal(sheet.querySelector('[data-set="leftOut"]').classList.contains("is-active"), true);
	assert.equal(sheet.querySelector(".xp-find").hidden, true, "find input hides while viewing filtered set");
	assert.match(sheet.querySelector(".xp-set").textContent, /Skipped: 1 photo in 1 folder\./);
	assert.equal(sheet.querySelector(".xp-head").textContent, "Folder in the libraryPhotosSize");
	await click(sheet.querySelector("[data-group]"));
	await settled(sheet);
	assert.equal(reads(sent, "left-out")[0].get("folder"), "photos/coco_2017/val2017");
	assert.match(sheet.querySelector(".xp-reason").textContent, /^The file is empty$/);
	await click(sheet.querySelector("[data-all]"));
	await settled(sheet);
	assert.equal(sheet.querySelector("[data-all]").classList.contains("is-active"), true);
	assert.equal(sheet.querySelector(".xp-find").hidden, false);
	assert.equal(sheet.querySelector('.xp-tree[role="treegrid"]').getAttribute("aria-label"), "Folders of the export");
	close(sheet);
});

const coast = rowsOf([
	{ path: "Camera/2019/06 Coast path/IMG_2041.CR3", bytes: 27e6, minnexItemId: "minnex_item_2041", pair: { kind: "raw_jpeg", name: "IMG_2041.jpg" } },
	{ path: "Camera/2019/06 Coast path/IMG_2041.jpg", bytes: 7.1e6, minnexItemId: "minnex_item_2041", seq: 1, pair: { kind: "raw_jpeg", name: "IMG_2041.CR3" } },
	{ path: "Phone/2021/Summer house/IMG_6102.HEIC", bytes: 2.4e6, minnexItemId: "minnex_item_6102", pair: { kind: "live", name: "IMG_6102.MOV" } },
	{ path: "Phone/2021/Summer house/IMG_6102.MOV", bytes: 3.8e6, minnexItemId: "minnex_item_6102", seq: 1, pair: { kind: "live", name: "IMG_6102.HEIC" } },
]);

test("clicking a file expands inline From source path mapping, kind, size, + .xmp, destination, and pair", async () => {
	const { engine } = fakeEngine(coast, {
		details: {
			"minnex_item_2041:0": { name: "IMG_2041.CR3", folder: "Camera/2019/06 Coast path", kind: "RAW", bytes: 27e6, libraryPath: "N:\\Photos\\Camera\\2019\\06 Coast path\\IMG_2041.CR3", libraryProblem: null, exportPath: "D:\\Export\\Library copy\\Camera\\2019\\06 Coast path\\IMG_2041.CR3", pair: { name: "IMG_2041.jpg", bytes: 7.1e6, kind: "raw_jpeg" } },
		},
	});
	const sheet = await settled(await openPreview(engine));
	const row = sheet.querySelector('[data-file="minnex_item_2041:0"]');
	assert.equal(row.querySelector(".xp-note").textContent, "RAW+JPEG pair");
	await click(row);
	await settled(sheet);
	const detail = sheet.querySelector(".xp-detail");
	assert.equal(detail.getAttribute("aria-label"), "IMG_2041.CR3");
	const text = detail.textContent;
	assert.match(text, /From N:\\Photos\\Camera\\2019\\06 Coast path\\IMG_2041\.CR3 · RAW · 27 MB · \+ \.xmp/);
	assert.match(text, /To D:\\Export\\Library copy\\Camera/);
	assert.match(text, /Pair: IMG_2041\.jpg · 7\.1 MB · RAW\+JPEG\. Both are written to this folder with the base name IMG_2041\./);
	close(sheet);
});

test("at phone width the preview is one level at a time", async (t) => {
	body.classList.add("mobile");
	t.after(() => body.classList.remove("mobile"));
	const { engine } = fakeEngine(coast);
	const sheet = await settled(await openPreview(engine));
	const folders = sheet.querySelectorAll(".xp-prow");
	assert.deepEqual(folders.map((row) => row.getAttribute("data-folder")), ["Camera", "Phone"]);
	assert.equal(folders[1].tagName, "BUTTON");
	await click(folders[1]);
	await settled(sheet);
	assert.equal(sheet.querySelector(".xp-step .xp-back").textContent, "‹ Export folder");
	assert.equal(sheet.querySelector(".xp-step b").textContent, "Phone");
	assert.equal(sheet.querySelector(".xp-step span").textContent, "Export folder");
	assert.equal(sheet.querySelector(".xp-stat").textContent, "1 photo · 2 files · 6.2 MB");
	assert.equal(sheet.querySelector(".xp-sum").hidden, true, "the summary gives way to the pin");
	assert.equal(sheet.querySelector(".xp-pin").hidden, false);
	await click(sheet.querySelector('[data-folder="Phone/2021"]'));
	await settled(sheet);
	await click(sheet.querySelector('[data-folder="Phone/2021/Summer house"]'));
	await settled(sheet);
	assert.equal(sheet.querySelector(".xp-step span").textContent, "Export folder › Phone › 2021");
	const heic = sheet.querySelector('.xp-pfile[data-file="minnex_item_6102:0"]');
	assert.equal(heic.querySelector(".xp-psub").textContent, "Live Photo pair with IMG_6102.MOV");
	await click(sheet.querySelector("[data-up]"));
	await settled(sheet);
	assert.equal(sheet.querySelector(".xp-step b").textContent, "2021");
	close(sheet);
});

test("the pin shows the totals and the folder once the summary leaves view", async () => {
	const { engine } = fakeEngine(standard);
	const sheet = await settled(await openPreview(engine, "D:\\Export\\Library copy"));
	const summary = sheet.querySelector(".xp-sum");
	const pin = sheet.querySelector(".xp-pin");
	assert.equal(pin.hidden, true);
	FakeObserver.watching(summary).go(summary);
	assert.equal(pin.hidden, false);
	assert.equal(pin.textContent, "32 photos · 32 files · 21 MB to D:\\Export\\Library copy");
	FakeObserver.watching(summary).come(summary);
	assert.equal(pin.hidden, true);
	close(sheet);
});

test("a preview the engine forgot is computed again once and refreshes filter counts; a second failure is shown", async () => {
	let failures = 1;
	let recomputes = 0;
	const forgot = () => new EngineError("That export preview is not known.", { status: 404, code: "NOT_FOUND" });
	const base = fakeEngine(retrieval, {
		fail: (call) => (call.path.includes("/folder?") && failures-- > 0 ? forgot() : null),
		groupsOf: { alreadyThere: { files: 4, photos: 4, folders: 1, groups: [{ path: "photos", files: 4, bytes: 4_000_000 }] } },
	});
	const origPost = base.engine.client.post;
	base.engine.client.post = async (path, body, signal) => {
		const res = await origPost(path, body, signal);
		if (path === "/exports/preview") {
			recomputes++;
			if (recomputes === 2) {
				return { ...res, alreadyThere: { files: 4, bytes: 4_000_000, folders: 1 }, leftOut: { photos: 2, bytes: 1_000_000, folders: 1 } };
			}
		}
		return res;
	};
	let sheet = await settled(await openPreview(base.engine));
	assert.equal(base.sent.filter((call) => call.path === "/exports/preview").length, 2, "one more preview");
	const folderReads = base.sent.filter((call) => call.path.includes("/folder?")).map((call) => call.path);
	assert.equal(folderReads.length, 2);
	assert.match(folderReads[1], /preview_2\/folder\?/, "the same read with the new id");
	assert.ok(sheet.querySelector('[data-folder="photos"]'));
	// Recomputed counts and enabled states are reflected in .xp-tools so the user can open Already there.
	const alreadyBtn = sheet.querySelector('[data-set="alreadyThere"]');
	const skippedBtn = sheet.querySelector('[data-set="leftOut"]');
	assert.equal(alreadyBtn.textContent, "Already there (4)");
	assert.equal(alreadyBtn.disabled, false);
	assert.equal(skippedBtn.textContent, "Skipped (2)");
	assert.equal(skippedBtn.disabled, false);
	await click(alreadyBtn);
	await settled(sheet);
	assert.equal(alreadyBtn.getAttribute("aria-pressed"), "true");
	assert.ok(sheet.querySelector('[data-group="photos"]'));
	close(sheet);

	const twice = fakeEngine(retrieval, { fail: (call) => (call.path.includes("/folder?") ? forgot() : null) });
	sheet = await settled(await openPreview(twice.engine));
	assert.equal(sheet.querySelector('.xp-list [role="alert"]').textContent, "That export preview is not known.");
	assert.ok(sheet.querySelector("[data-preview-totals]"), "the summary stays");
	close(sheet);
});

test("a refused preview shows the engine's message, and Back restores the form and Export label", async () => {
	const { engine } = fakeEngine(standard, { refuse: new EngineError("12 photos are still being added. Start the export when they are done.", { status: 409, code: "export_not_ready" }) });
	const sheet = await settled(await openPreview(engine, "D:\\Export\\Later"));
	assert.equal(sheet.querySelector('[data-preview-part] [role="alert"]').textContent, "12 photos are still being added. Start the export when they are done.");
	assert.deepEqual(sheet.querySelectorAll(".app-modal-foot .btn").map((button) => button.textContent), ["Cancel", "Back", "Start export"]);
	await click(sheet.querySelector("[data-preview-back]"));
	assert.equal(sheet.querySelector("form").hidden, false);
	assert.equal(sheet.querySelector("[data-preview-part]"), null);
	assert.equal(sheet.querySelector('input[name="folder"]').value, "D:\\Export\\Later");
	assert.equal(sheet.querySelector(".app-modal-title span").textContent, "2 photos");
	assert.deepEqual(sheet.querySelectorAll(".app-modal-foot .btn").map((button) => button.textContent), ["Cancel", "Preview", "Export"]);
	assert.ok(sheet.classList.contains("narrow"));
	assert.equal(document.activeElement, sheet.querySelector("[data-preview]"), "the focus is on Preview");
	close(sheet);
});

test("Export starts the same export with and without the preview", async () => {
	const without = fakeEngine(standard);
	openExportSheet({ scope: { view: {} }, count: 2, engine: without.engine });
	let sheet = sheetEl();
	const input = sheet.querySelector('input[name="folder"]');
	input.value = "D:\\Export";
	for (const listener of input.listeners.get("input") ?? []) listener({ type: "input", target: input });
	await click(sheet.querySelector("[data-export-start]"));
	await settle();
	assert.deepEqual(without.sent.filter((call) => call.method === "POST").map((call) => call.path), ["/exports"]);
	const plain = without.sent.find((call) => call.path === "/exports").body;

	const withPreview = fakeEngine(standard);
	sheet = await settled(await openPreview(withPreview.engine, "D:\\Export"));
	await click(sheet.querySelector("[data-export-start]"));
	await settle();
	const started = withPreview.sent.find((call) => call.path === "/exports").body;
	assert.deepEqual(started, plain);
	assert.equal("previewId" in started, false);
	assert.equal(sheetEl(), null, "the sheet closed after the start");
});

test("Back, Start export and closing the sheet stop a read that is held, and nothing is drawn after", async () => {
	for (const how of ["back", "export", "close"]) {
		const { sent, held, engine } = fakeEngine(retrieval, { hold: (call) => call.path.includes("/folder?") });
		const sheet = await openPreview(engine);
		await settle();
		const read = sent.find((call) => call.path.includes("/folder?"));
		assert.ok(read, `${how}: a folder read is held`);
		const part = sheet.querySelector("[data-preview-part]");
		if (how === "back") await click(sheet.querySelector("[data-preview-back]"));
		else if (how === "export") await click(sheet.querySelector("[data-export-start]"));
		else close(sheet);
		assert.equal(read.signal.aborted, true, `${how} aborts the read`);
		for (const go of held) go();
		await settle();
		assert.equal(part.querySelector(".xp-folder"), null, `${how}: nothing is drawn after`);
		if (sheetEl()) close(sheetEl());
	}
});

test("no text of the sheet or the preview has an em dash", () => {
	assert.ok(rendered.length > 5);
	for (const html of rendered) assert.doesNotMatch(html, /\u2014/);
	for (const file of ["export-preview.mjs", "export-preview-words.mjs", "export-sheet.mjs"]) {
		assert.doesNotMatch(readFileSync(new URL(`../../apps/web/src/library/${file}`, import.meta.url), "utf8"), /\u2014/, file);
	}
});

test("a sidecar row follows its file with its name, no size and no details to open, and edited copies are tagged", async () => {
	const { fileRow, phoneFile } = await import("../../apps/web/src/library/export-preview-words.mjs");
	const file = { minnexItemId: "minnex_item_a", role: "visual", folder: "2019", name: "IMG_0003.HEIC", bytes: 2_400_000, suffixed: false, seq: 0, kind: "HEIC", pair: null };
	const edited = { ...file, role: "edited", name: "IMG_0003_edited.jpg", seq: 1 };
	const sidecar = { ...file, role: "sidecar", name: "IMG_0003.HEIC.xmp", bytes: null, kind: "XMP" };
	const row = fileRow(sidecar, 1);
	assert.match(row, /IMG_0003\.HEIC\.xmp/);
	assert.match(row, /XMP sidecar/);
	assert.doesNotMatch(row, /data-file=|tabindex=|aria-expanded=/, "a sidecar opens no details");
	assert.doesNotMatch(row, /0 B/, "a sidecar shows no size before it is made");
	assert.match(fileRow(file, 1), /data-file="minnex_item_a:0"/, "its file still opens its details");
	assert.match(fileRow(edited, 1), /edited copy/, "edited copy is tagged cleanly");
	const phone = phoneFile(sidecar);
	assert.match(phone, /^<div class="xp-prow xp-pfile">/);
	assert.doesNotMatch(phone, /data-file=|<button/);
});

test("Preview surfaces calm naming notices for fallback names, fallback folders, duplicates, and shortened names", async () => {
	const rows = [
		{ minnexItemId: "minnex_item_1", role: "visual", folder: "", name: "scan_001.jpg", bytes: 400_000, suffixed: false, fallbackName: true, shortened: false, seq: 0, kind: "JPEG", pair: null },
		{ minnexItemId: "minnex_item_1", role: "sidecar", folder: "", name: "scan_001.jpg.xmp", bytes: null, suffixed: false, fallbackName: false, shortened: false, seq: 0, kind: "XMP", pair: null },
		{ minnexItemId: "minnex_item_2", role: "visual", folder: "", name: "Ada, Ola.jpg", bytes: 200_000, suffixed: false, fallbackName: false, shortened: true, seq: 0, kind: "JPEG", pair: null },
		{ minnexItemId: "minnex_item_3", role: "visual", folder: "", name: "Ada (1).jpg", bytes: 250_000, suffixed: true, fallbackName: false, shortened: false, seq: 0, kind: "JPEG", pair: null },
	];
	const { engine } = fakeEngine(rows, {
		over: {
			naming: { duplicateNames: 1, fallbackNames: 1, fallbackFolders: 3, shortened: 1 },
		},
		details: {
			"minnex_item_1:0": {
				name: "scan_001.jpg",
				folder: "",
				kind: "JPEG",
				bytes: 400_000,
				suffixed: false,
				fallbackName: true,
				shortened: false,
				libraryPath: "/Photos/Scans/scan_001.jpg",
				libraryProblem: null,
				exportPath: "/Users/alex/Desktop/scan_001.jpg",
				pair: null,
			},
		},
	});
	const sheet = await settled(await openPreview(engine, "/Users/alex/Desktop"));
	const notices = sheet.querySelector("[data-preview-notices]");
	assert.ok(notices, "naming notices render inside the preview summary");
	const lines = notices.querySelectorAll("p").map((p) => p.textContent);
	assert.deepEqual(lines, [
		"1 photo had no value for this file name template and will use its original file name.",
		"3 photos had no value for this folder template and will go directly in the export folder.",
		"1 photo shared a file name and will get a numbered suffix like (1).",
		"1 photo had a long name that was shortened to fit file-system limits.",
	]);

	const fallbackRow = sheet.querySelector('[data-file="minnex_item_1:0"]');
	assert.equal(fallbackRow.querySelector(".xp-note").textContent, "original name");
	const shortenedRow = sheet.querySelector('[data-file="minnex_item_2:0"]');
	assert.equal(shortenedRow.querySelector(".xp-note").textContent, "shortened");

	await click(fallbackRow);
	await settled(sheet);
	assert.match(sheet.querySelector(".xp-detail").textContent, /Used the original file name because this photo had no value for the file name template\./);
	close(sheet);

	// Clean exports with zero naming adjustments render no notice box at all.
	const clean = fakeEngine(standard, { over: { naming: { duplicateNames: 0, fallbackNames: 0, fallbackFolders: 0, shortened: 0 } } });
	const cleanSheet = await settled(await openPreview(clean.engine, "/Users/alex/Desktop"));
	assert.equal(cleanSheet.querySelector("[data-preview-notices]"), null);
	close(cleanSheet);
});

test("Preview file detail shows a calm disconnected-drive notice when libraryProblem is not_connected", async () => {
	const { engine } = fakeEngine(coast, {
		details: {
			"minnex_item_2041:0": {
				name: "IMG_2041.CR3",
				folder: "Camera/2019/06 Coast path",
				kind: "RAW",
				bytes: 27e6,
				libraryPath: null,
				libraryProblem: "not_connected",
				exportPath: "D:\\Export\\IMG_2041.CR3",
				pair: null,
			},
		},
	});
	const sheet = await settled(await openPreview(engine));
	await click(sheet.querySelector('[data-file="minnex_item_2041:0"]'));
	await settled(sheet);
	assert.match(sheet.querySelector(".xp-detail").textContent, /Drive not connected\. Connect the drive to export this original file\./);
	close(sheet);
});
