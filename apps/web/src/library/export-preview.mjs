// The export preview (FR-32-023): what an export would write, computed by the engine with the rules of the export job
// and written nowhere. A flat typographic summary, quiet inline filters (All, Already there, Skipped), find, sort,
// and a hairline folder and file tree with expandable inline source path details.
// A preview of 500 files or fewer is drawn fully open from its first answer.
import {
	countLine, crumbsHtml, detailHtml, errorLine, fileKey, fileRow, filterCounts, folderRow, FOUND_HEAD, foundText, groupRow, headHtml, lastPart,
	LEFT_HEAD, leftOutRow, phoneFile, phoneFolder, phoneGroup, phoneLeftOut, phoneStep, pinHtml, setHtml, summaryHtml,
	THERE_HEAD, toolsHtml, TREE_HEAD, treeTail, WAIT,
} from "./export-preview-words.mjs";
import { esc } from "../ui/format.mjs";

/** The rows of one read of folders, files or groups. */
const PAGE = 200;
/** The most files a preview draws fully open from its first answer. */
const SMALL = 500;
/** How long after the last key a find is read. */
const FIND_WAIT = 250;

const parentOf = (path) => (path.includes("/") ? path.slice(0, path.lastIndexOf("/")) : "");
const isBelow = (path, folder) => (folder === "" ? path !== "" : path.startsWith(`${folder}/`));
const byName = (a, b) => {
	const left = a.name.toLowerCase();
	const right = b.name.toLowerCase();
	return left < right ? -1 : left > right ? 1 : 0;
};
const bySize = (a, b) => b.bytes - a.bytes || byName(a, b);
/** Rows in pages of the size of a read: a page out of view is not laid out. */
const page = (html) => `<div class="xp-page" role="none">${html}</div>`;
function paged(items, draw) {
	const pages = [];
	for (let at = 0; at < items.length; at += PAGE) pages.push(page(items.slice(at, at + PAGE).map((item, index) => draw(item, at + index)).join("")));
	return pages.join("");
}
/** Marks a row's markup as the last one drawn of a list that reads more when it comes into view. */
const more = (html, key) => html.replace(/^<(\w+) /, (_, tag) => `<${tag} data-more="${key.replace(/"/g, "&quot;")}" `);

/**
 * @param {object} options
 * @param {{ exports: object }} options.engine
 * @param {HTMLElement} options.box       the preview part of the sheet
 * @param {HTMLElement} options.scroller  the element that scrolls (the sheet's body)
 * @param {object} options.settings       the settings the export would start with
 * @returns {{ stop: () => void }}
 */
export function createExportPreview({ engine, box, scroller, settings }) {
	const controller = new AbortController();
	const { signal } = controller;
	let stopped = false;
	let answer = null;
	let epoch = 0;
	let findTimer = null;
	let summaryWatch = null;
	let moreWatch = null;
	const state = {
		sort: "name",
		find: "",
		view: "tree",
		small: false,
		allOpen: true,
		levels: new Map(),
		open: new Set(),
		last: "",
		phonePath: "",
		selected: null,
		details: new Map(),
		sets: new Map(),
	};
	const phone = () => document.body.classList.contains("mobile");

	box.innerHTML = WAIT;
	start();

	async function start() {
		try {
			answer = await engine.exports.preview(settings, signal);
		} catch (error) {
			if (stopped || error?.name === "AbortError") return;
			box.innerHTML = errorLine(error.message);
			return;
		}
		if (stopped) return;
		state.small = answer.files <= SMALL;
		state.allOpen = state.small;
		if (state.small) buildSmall();
		drawFrame();
		if (!state.small) loadLevel("");
		else drawList();
	}

	/**
	 * Reads with the id of the preview. When the engine no longer keeps the preview (404), it is computed again once
	 * with the same settings, the summary is drawn again, and the read is done again.
	 */
	async function read(call) {
		try {
			return await call(answer.previewId);
		} catch (error) {
			if (error?.name === "AbortError" || error?.status !== 404) throw error;
			const again = await engine.exports.preview(settings, signal);
			if (stopped) throw new DOMException("Stopped", "AbortError");
			answer = again;
			drawSummary();
			drawTools();
			return call(answer.previewId);
		}
	}

	// ---------- The tree ----------

	function newLevel(path) {
		return { path, folders: [], foldersTotal: 0, count: null, filesHere: 0, files: [], read: false, busy: false, error: "" };
	}

	/** A preview of few files: every level counted from its rows, with no read. */
	function buildSmall() {
		const levels = new Map();
		const ensure = (path) => {
			if (!levels.has(path)) {
				levels.set(path, { ...newLevel(path), read: true, subs: new Set(), ids: new Set(), count: { photos: 0, files: 0, bytes: 0 } });
				if (path !== "") ensure(parentOf(path)).subs.add(path);
			}
			return levels.get(path);
		};
		for (const row of answer.rows) {
			ensure(row.folder).files.push(row);
			for (let path = row.folder; ; path = parentOf(path)) {
				const level = ensure(path);
				level.ids.add(row.minnexItemId);
				level.count.files++;
				level.count.bytes += row.bytes ?? 0;
				if (path === "") break;
			}
		}
		ensure("");
		for (const level of levels.values()) level.count.photos = level.ids.size;
		for (const level of levels.values()) {
			level.filesHere = level.files.length;
			level.folders = [...level.subs].map((path) => ({ name: lastPart(path), path, ...levels.get(path).count }));
			level.foldersTotal = level.folders.length;
			state.open.add(level.path);
		}
		state.levels = levels;
		sortSmall();
	}

	function sortSmall() {
		const order = state.sort === "size" ? bySize : byName;
		for (const level of state.levels.values()) {
			level.folders.sort(order);
			level.files.sort(order);
		}
	}

	/** Reads a level of a large preview: its subfolders, then the files directly in it. */
	async function loadLevel(path) {
		const level = state.levels.get(path) ?? newLevel(path);
		state.levels.set(path, level);
		await moreFolders(level);
		if (level.read && level.filesHere > 0 && level.files.length === 0) await moreFiles(level);
	}

	async function moreFolders(level) {
		if (level.busy || (level.read && level.folders.length >= level.foldersTotal)) return;
		const at = epoch;
		level.busy = true;
		try {
			const pageData = await read((id) => engine.exports.previewFolder(id, { path: level.path, sort: state.sort, offset: level.folders.length, limit: PAGE }, signal));
			if (stopped || at !== epoch) return;
			level.count = { photos: pageData.photos, files: pageData.files, bytes: pageData.bytes };
			level.filesHere = pageData.filesHere;
			level.foldersTotal = pageData.page.total;
			level.folders.push(...pageData.folders);
			level.read = true;
			level.error = "";
		} catch (error) {
			if (stopped || at !== epoch || error?.name === "AbortError") return;
			level.error = error.message;
		} finally {
			if (at === epoch) level.busy = false;
		}
		drawLevelInPlace(level.path);
	}

	async function moreFiles(level) {
		if (level.busy || level.files.length >= level.filesHere) return;
		const at = epoch;
		level.busy = true;
		try {
			const pageData = await read((id) => engine.exports.previewFiles(id, { folder: level.path, sort: state.sort, offset: level.files.length, limit: PAGE }, signal));
			if (stopped || at !== epoch) return;
			const drawn = level.files.length > 0;
			level.files.push(...pageData.rows);
			level.error = "";
			level.busy = false;
			// A next page is added under the rows drawn, so a long folder is not drawn again for every page.
			if (drawn && appendFiles(level, pageData.rows)) return;
		} catch (error) {
			if (stopped || at !== epoch || error?.name === "AbortError") return;
			level.error = error.message;
		} finally {
			if (at === epoch) level.busy = false;
		}
		drawLevelInPlace(level.path);
	}

	/** Adds a page of files of a level under its last row drawn, with the count line brought up to date. */
	function appendFiles(level, added) {
		const key = `files:${level.path}`;
		const marker = markerOf(key);
		if (!marker) return false;
		const rest = level.files.length < level.filesHere;
		const onPhone = marker.classList.contains("xp-prow");
		const depth = Number(marker.getAttribute("aria-level") ?? 1) - 1;
		const html = added.map((row, at) => {
			const drawn = onPhone ? phoneFile(row, { open: state.selected === fileKey(row) }) : fileRow(row, depth, { open: state.selected === fileKey(row) });
			return (rest && at === added.length - 1 ? more(drawn, key) : drawn) + detailFor(fileKey(row), depth);
		}).join("");
		placeAfter(marker, html);
		const count = box.querySelector(`[data-count="${CSS.escape(level.path)}"]`);
		if (count && rest) count.outerHTML = countLine(level.files.length, level.filesHere, level.path);
		else count?.remove();
		watchMore();
		return true;
	}

	/** Adds a page of rows of an open group under its last row drawn. */
	function appendGroup(set, path, added, group) {
		const key = `group:${path}`;
		const marker = markerOf(key);
		if (!marker) return false;
		const rest = group.rows.length < group.total;
		const onPhone = marker.classList.contains("xp-prow");
		const find = set.kind === "found" ? state.find : "";
		const html = added.map((row, at) => {
			let drawn;
			if (set.kind === "leftOut") drawn = onPhone ? phoneLeftOut(row) : leftOutRow(row);
			else drawn = onPhone ? phoneFile(row, { find, open: state.selected === fileKey(row) }) : fileRow(row, 1, { find, open: state.selected === fileKey(row), columns: 3 });
			return (rest && at === added.length - 1 ? more(drawn, key) : drawn) + (set.kind === "leftOut" ? "" : detailFor(fileKey(row), 1));
		}).join("");
		placeAfter(marker, html);
		watchMore();
		return true;
	}

	function markerOf(key) {
		return box.querySelector(`[data-more="${CSS.escape(key)}"]`);
	}

	/** Puts a page of rows after the page of the row that read it. */
	function placeAfter(marker, html) {
		marker.removeAttribute("data-more");
		(marker.closest(".xp-page") ?? marker).insertAdjacentHTML("afterend", page(html));
	}

	function toggleFolder(path) {
		if (state.open.has(path)) {
			for (const open of [...state.open]) if (open === path || isBelow(open, path)) state.open.delete(open);
			state.allOpen = false;
			if (state.last === path || isBelow(state.last, path)) state.last = parentOf(path);
			drawLevelInPlace(path);
			return;
		}
		state.open.add(path);
		state.last = path;
		if (state.small || state.levels.get(path)?.read) drawLevelInPlace(path);
		else {
			box.querySelector(`[data-folder="${CSS.escape(path)}"]`)?.setAttribute("aria-expanded", "true");
			drawPlace();
			loadLevel(path);
		}
	}

	function enterFolder(path) {
		state.phonePath = path;
		state.selected = null;
		scroller.scrollTop = 0;
		if (state.small || state.levels.get(path)?.read) drawFrame();
		else {
			drawFrame();
			loadLevel(path);
		}
	}

	function crumb(path) {
		for (const open of [...state.open]) if (isBelow(open, path)) state.open.delete(open);
		if (!state.small) state.open.add(path);
		state.last = path;
		if (path !== "") state.allOpen = false;
		drawList();
		if (path === "") scroller.scrollTop = 0;
		else box.querySelector(`[data-folder="${CSS.escape(path)}"]`)?.scrollIntoView?.({ block: "start" });
	}

	// ---------- Find and the filtered lists ----------

	function newSet(kind) {
		return { kind, groups: [], total: 0, meta: null, busy: false, error: "", open: new Map() };
	}

	async function moreGroups(set) {
		if (set.busy || (set.meta && set.groups.length >= set.total)) return;
		const at = epoch;
		set.busy = true;
		const query = set.kind === "found" ? { find: state.find } : { set: set.kind };
		try {
			const pageData = await read((id) => engine.exports.previewGroups(id, { ...query, sort: state.sort, offset: set.groups.length, limit: PAGE }, signal));
			if (stopped || at !== epoch) return;
			set.meta = { files: pageData.files, photos: pageData.photos, folders: pageData.folders };
			set.total = pageData.page.total;
			set.groups.push(...pageData.groups);
			set.error = "";
		} catch (error) {
			if (stopped || at !== epoch || error?.name === "AbortError") return;
			set.error = error.message;
		} finally {
			if (at === epoch) set.busy = false;
		}
		drawTools();
		drawList();
	}

	async function moreInGroup(set, path) {
		const group = set.open.get(path);
		if (!group || group.busy || (group.read && group.rows.length >= group.total)) return;
		const at = epoch;
		group.busy = true;
		const pageQuery = { offset: group.rows.length, limit: PAGE };
		try {
			const answered = await read((id) => (set.kind === "leftOut"
				? engine.exports.previewLeftOut(id, { folder: path, ...pageQuery }, signal)
				: engine.exports.previewFiles(id, { folder: path, sort: state.sort, ...pageQuery, ...(set.kind === "found" ? { find: state.find } : { set: "alreadyThere" }) }, signal)));
			if (stopped || at !== epoch) return;
			const drawn = group.rows.length > 0;
			group.rows.push(...answered.rows);
			group.total = answered.page.total;
			group.read = true;
			group.error = "";
			group.busy = false;
			if (drawn && appendGroup(set, path, answered.rows, group)) return;
		} catch (error) {
			if (stopped || at !== epoch || error?.name === "AbortError") return;
			group.error = error.message;
		} finally {
			if (at === epoch) group.busy = false;
		}
		drawList();
	}

	function toggleGroup(path) {
		const set = currentSet();
		if (!set) return;
		if (set.open.has(path)) {
			set.open.delete(path);
			drawList();
			return;
		}
		set.open.set(path, { rows: [], total: 0, read: false, busy: false, error: "" });
		drawList();
		moreInGroup(set, path);
	}

	function currentSet() {
		if (state.view === "tree") return null;
		const key = state.view === "find" ? "found" : state.view;
		if (!state.sets.has(key)) state.sets.set(key, newSet(key));
		return state.sets.get(key);
	}

	function setFind(text) {
		if (text === state.find && (state.view === "find" || (state.view === "tree" && !text))) return;
		state.find = text;
		state.sets.delete("found");
		state.view = text ? "find" : "tree";
		state.selected = null;
		drawTools();
		drawPlace();
		drawList();
		if (text) moreGroups(currentSet());
	}

	function openSet(kind) {
		if (kind === "alreadyThere" && (answer?.alreadyThere?.files ?? 0) === 0) return;
		if (kind === "leftOut" && (answer?.leftOut?.photos ?? 0) === 0) return;
		if (state.view === kind) {
			closeSet();
			return;
		}
		state.view = kind;
		state.selected = null;
		drawTools();
		const set = currentSet();
		drawPlace();
		drawList();
		if (!set.meta) moreGroups(set);
	}

	function closeSet() {
		state.view = state.find ? "find" : "tree";
		drawTools();
		drawPlace();
		drawList();
	}

	// ---------- Sort and details ----------

	function setSort(sort) {
		if (sort === state.sort) return;
		state.sort = sort;
		drawTools();
		if (state.small) {
			sortSmall();
			drawList();
			return;
		}
		epoch++;
		// Every open level, the groups and the open groups are read again in the new order.
		const open = [...state.levels.keys()].filter((path) => path === "" || state.open.has(path) || path === state.phonePath || isBelow(state.phonePath, path));
		state.levels = new Map(open.map((path) => [path, newLevel(path)]));
		const sets = [...state.sets.values()].map((set) => {
			const fresh = newSet(set.kind);
			for (const path of set.open.keys()) fresh.open.set(path, { rows: [], total: 0, read: false, busy: false, error: "" });
			return fresh;
		});
		state.sets = new Map(sets.map((set) => [set.kind, set]));
		drawList();
		for (const path of open) loadLevel(path);
		const set = currentSet();
		if (set) {
			moreGroups(set);
			for (const path of set.open.keys()) moreInGroup(set, path);
		}
	}

	async function toggleFile(key) {
		if (state.selected === key) {
			state.selected = null;
			drawDetail();
			return;
		}
		state.selected = key;
		drawDetail();
		if (state.details.has(key)) return;
		const at = key.lastIndexOf(":");
		const minnexItemId = key.slice(0, at);
		const seq = Number(key.slice(at + 1));
		try {
			const file = await read((id) => engine.exports.previewFile(id, { minnexItemId, seq }, signal));
			if (stopped) return;
			state.details.set(key, { file });
		} catch (error) {
			if (stopped || error?.name === "AbortError") return;
			state.details.set(key, { error: error.message });
		}
		if (state.selected === key) drawDetail();
	}

	function detailFor(key, level = 0) {
		if (state.selected !== key) return "";
		const entry = state.details.get(key);
		if (!entry) return `<div class="xp-detail" role="region" aria-busy="true" style="--lv: ${level}"></div>`;
		return entry.error ? `<div class="xp-detail" role="region" style="--lv: ${level}">${errorLine(entry.error)}</div>` : detailHtml(entry.file, level);
	}

	/** Shows the details of the file selected under its row, and no other, without drawing the list again. */
	function drawDetail() {
		const list = box.querySelector(".xp-list");
		if (stopped || !list) return;
		for (const detail of list.querySelectorAll(".xp-detail")) detail.remove();
		for (const row of list.querySelectorAll("[data-file].open")) {
			row.classList.remove("open");
			row.setAttribute("aria-expanded", "false");
		}
		const key = state.selected;
		const row = key ? list.querySelector(`[data-file="${CSS.escape(key)}"]`) : null;
		if (!row) return;
		row.classList.add("open");
		row.setAttribute("aria-expanded", "true");
		const level = Math.max(0, Number(row.getAttribute("aria-level") ?? 1) - 1);
		row.insertAdjacentHTML("afterend", detailFor(key, level));
	}

	// ---------- Drawing ----------

	function drawFrame() {
		const summary = summaryHtml(answer, settings);
		box.innerHTML = `<div class="xp-pin" hidden></div>${summary}<div class="xp-top"><div class="xp-stepbox"></div><div class="xp-tools"></div><div class="xp-place"></div></div><div class="xp-list"></div>`;
		box.querySelector(".xp-tools").innerHTML = toolsHtml({ find: state.find, found: null, sort: state.sort, view: state.view, answer });
		const input = box.querySelector('input[name="find"]');
		input.addEventListener("input", () => {
			clearTimeout(findTimer);
			box.querySelector(".xp-clear").hidden = input.value === "";
			findTimer = setTimeout(() => setFind(input.value.trim()), FIND_WAIT);
		});
		watchSummary();
		drawSummary();
		drawTools();
		drawPlace();
		drawList();
	}

	function drawSummary() {
		const summary = box.querySelector(".xp-sum");
		if (!summary) return;
		summary.outerHTML = summaryHtml(answer, settings);
		const next = box.querySelector(".xp-sum");
		next.hidden = phone() && state.phonePath !== "";
		box.querySelector(".xp-pin").innerHTML = pinHtml(answer);
		if (next.hidden) showPin(true);
		watchSummary();
	}

	function showPin(on) {
		const pin = box.querySelector(".xp-pin");
		if (!pin) return;
		pin.hidden = !on;
		measure();
	}

	function watchSummary() {
		if (typeof IntersectionObserver !== "function") return;
		summaryWatch?.disconnect();
		summaryWatch = new IntersectionObserver((entries) => {
			if (stopped) return;
			const entry = entries.at(-1);
			if (entry) showPin(!entry.isIntersecting || (phone() && state.phonePath !== ""));
		}, { root: scroller });
		const summary = box.querySelector(".xp-sum");
		if (summary) summaryWatch.observe(summary);
	}

	function drawTools() {
		const tools = box.querySelector(".xp-tools");
		if (!tools) return;
		const inSet = state.view === "alreadyThere" || state.view === "leftOut";
		const findField = tools.querySelector(".xp-find");
		if (findField) findField.hidden = inSet;
		const found = state.view === "find" ? state.sets.get("found")?.meta : null;
		tools.querySelector(".xp-found").textContent = foundText(found);
		tools.querySelector(".xp-clear").hidden = state.find === "" && tools.querySelector('input[name="find"]').value === "";
		const { allLabel, thereCount, thereLabel, skippedCount, skippedLabel } = filterCounts(answer);
		const allBtn = tools.querySelector("[data-all]");
		if (allBtn) {
			const allOn = !inSet;
			allBtn.textContent = allLabel;
			allBtn.classList.toggle("is-active", allOn);
			allBtn.setAttribute("aria-pressed", String(allOn));
		}
		for (const setBtn of tools.querySelectorAll("[data-set]")) {
			const kind = setBtn.dataset.set;
			if (kind === "alreadyThere") {
				setBtn.textContent = thereLabel;
				setBtn.disabled = thereCount === 0;
			} else if (kind === "leftOut") {
				setBtn.textContent = skippedLabel;
				setBtn.disabled = skippedCount === 0;
			}
			const on = kind === state.view;
			setBtn.classList.toggle("is-active", on);
			setBtn.setAttribute("aria-pressed", String(on));
		}
		for (const button of tools.querySelectorAll("[data-sort]")) {
			const on = button.dataset.sort === state.sort;
			button.classList.toggle("on", on);
			button.setAttribute("aria-pressed", String(on));
		}
	}

	function drawPlace() {
		const place = box.querySelector(".xp-place");
		const step = box.querySelector(".xp-stepbox");
		if (!place) return;
		const summary = box.querySelector(".xp-sum");
		const inFolder = phone() && state.phonePath !== "" && state.view === "tree";
		if (summary) summary.hidden = inFolder;
		if (inFolder) showPin(true);
		step.innerHTML = inFolder ? phoneStep(state.phonePath, levelCount(state.phonePath)) : "";
		if (state.view === "alreadyThere" || state.view === "leftOut") {
			const set = currentSet();
			place.innerHTML = set.meta ? setHtml(state.view, set.meta) : setHtml(state.view, { files: 0, photos: 0, folders: 0 });
		} else if (state.view === "find" || inFolder) {
			place.innerHTML = "";
		} else {
			// At phone width the tree is one level at a time, never drawn open.
			const path = phone() ? "" : state.last;
			place.innerHTML = crumbsHtml(path, treeTail(answer.tree, !phone() && state.small && state.allOpen));
		}
	}

	function levelCount(path) {
		if (path === "") return answer;
		const parent = state.levels.get(parentOf(path));
		const listed = parent?.folders.find((folder) => folder.path === path);
		return listed ?? state.levels.get(path)?.count ?? { photos: 0, files: 0, bytes: 0 };
	}

	function drawList() {
		if (stopped) return;
		const list = box.querySelector(".xp-list");
		if (!list) return;
		const focused = document.activeElement;
		const focusKey = focused && list.contains(focused) ? ["data-folder", "data-file", "data-group"].map((name) => [name, focused.getAttribute?.(name)]).find(([, value]) => value != null) : null;
		drawPlace();
		list.innerHTML = phone() ? phoneList() : treeList();
		if (focusKey) list.querySelector(`[${focusKey[0]}="${CSS.escape(focusKey[1])}"]`)?.focus?.({ preventScroll: true });
		watchMore();
		measure();
	}

	function treeList() {
		if (state.view === "tree") {
			const rows = [];
			drawLevel("", 0, rows);
			return `<div class="xp-tree" role="treegrid" aria-label="Folders of the export">${headHtml(TREE_HEAD)}${rows.join("")}</div>`;
		}
		const set = currentSet();
		const head = state.view === "find" ? FOUND_HEAD : state.view === "leftOut" ? LEFT_HEAD : THERE_HEAD;
		const label = state.view === "find" ? "Where the files found go" : state.view === "leftOut" ? "Photos left out" : "Files already in the folder";
		const kind = state.view === "find" ? "found" : state.view;
		const rows = [];
		set.groups.forEach((group, at) => {
			const open = set.open.get(group.path);
			let row = groupRow(group, Boolean(open), kind);
			if (at === set.groups.length - 1 && set.groups.length < set.total) row = more(row, "groups");
			rows.push(row);
			if (open) rows.push(...groupRows(set, group.path, open, 3));
		});
		if (set.error) rows.push(errorLine(set.error));
		return `<div class="xp-tree xp-groups" role="treegrid" aria-label="${label}">${headHtml(head)}${rows.join("")}</div>`;
	}

	function groupRows(set, path, group, columns) {
		const rows = [];
		rows.push(paged(group.rows, (row, at) => {
			let html = set.kind === "leftOut" ? leftOutRow(row) : fileRow(row, 1, { find: set.kind === "found" ? state.find : "", open: state.selected === fileKey(row), columns });
			if (at === group.rows.length - 1 && group.rows.length < group.total) html = more(html, `group:${path}`);
			return set.kind === "leftOut" ? html : html + detailFor(fileKey(row), 1);
		}));
		if (group.error) rows.push(errorLine(group.error));
		return rows;
	}

	/** The rows of a level: its subfolders (each open one with its own rows under it), the count line, then its files. */
	function drawLevel(path, depth, rows) {
		const level = state.levels.get(path);
		if (!level) return;
		level.folders.forEach((folder, at) => {
			const open = state.open.has(folder.path);
			let row = folderRow(folder, depth, open);
			if (at === level.folders.length - 1 && level.folders.length < level.foldersTotal) row = more(row, `folders:${path}`);
			// The rows of each folder are in a part of their own, drawn again alone when the folder opens, closes or reads.
			rows.push(row, `<div class="xp-level" role="none" data-level="${esc(folder.path)}">`);
			if (open) drawLevel(folder.path, depth + 1, rows);
			rows.push("</div>");
		});
		const fileDepth = path === "" ? 0 : depth;
		if (level.files.length < level.filesHere) rows.push(countLine(level.files.length, level.filesHere, path));
		rows.push(paged(level.files, (row, at) => {
			const html = fileRow(row, fileDepth, { open: state.selected === fileKey(row) });
			return (at === level.files.length - 1 && level.files.length < level.filesHere ? more(html, `files:${path}`) : html) + detailFor(fileKey(row), fileDepth);
		}));
		if (level.error) rows.push(errorLine(level.error));
	}

	/** Draws the rows of one folder of the tree again, in its own part, without the rest of the list. */
	function drawLevelInPlace(path) {
		const part = path === "" || phone() || state.view !== "tree" ? null : box.querySelector(`.xp-level[data-level="${CSS.escape(path)}"]`);
		if (!part) {
			drawList();
			return;
		}
		const rows = [];
		if (state.open.has(path)) {
			drawLevel(path, path.split("/").length, rows);
		}
		part.innerHTML = rows.join("");
		box.querySelector(`[data-folder="${CSS.escape(path)}"]`)?.setAttribute("aria-expanded", String(state.open.has(path)));
		drawPlace();
		watchMore();
		measure();
	}

	function phoneList() {
		if (state.view === "tree") {
			const path = state.phonePath;
			const level = state.levels.get(path);
			if (!level) return "";
			const rows = level.folders.map((folder, at) => {
				const row = phoneFolder(folder);
				return at === level.folders.length - 1 && level.folders.length < level.foldersTotal ? more(row, `folders:${path}`) : row;
			});
			if (level.files.length < level.filesHere) rows.push(countLine(level.files.length, level.filesHere, path));
			rows.push(paged(level.files, (row, at) => {
				const html = phoneFile(row, { open: state.selected === fileKey(row) });
				return (at === level.files.length - 1 && level.files.length < level.filesHere ? more(html, `files:${path}`) : html) + detailFor(fileKey(row), 0);
			}));
			if (level.error) rows.push(errorLine(level.error));
			return `<div class="xp-plist">${rows.join("")}</div>`;
		}
		const set = currentSet();
		const kind = state.view === "find" ? "found" : state.view;
		const rows = [];
		set.groups.forEach((group, at) => {
			const open = set.open.get(group.path);
			let row = phoneGroup(group, Boolean(open), kind);
			if (at === set.groups.length - 1 && set.groups.length < set.total) row = more(row, "groups");
			rows.push(row);
			if (!open) return;
			rows.push(paged(open.rows, (file, index) => {
				let html = set.kind === "leftOut" ? phoneLeftOut(file) : phoneFile(file, { find: kind === "found" ? state.find : "", open: state.selected === fileKey(file) });
				if (index === open.rows.length - 1 && open.rows.length < open.total) html = more(html, `group:${group.path}`);
				return set.kind === "leftOut" ? html : html + detailFor(fileKey(file));
			}));
			if (open.error) rows.push(errorLine(open.error));
		});
		if (set.error) rows.push(errorLine(set.error));
		return `<div class="xp-plist">${rows.join("")}</div>`;
	}

	/** Watches the last row of every list that has more to read; when it comes into view, the next rows are read. */
	function watchMore() {
		if (typeof IntersectionObserver !== "function") return;
		moreWatch ??= new IntersectionObserver((entries) => {
			for (const entry of entries) if (entry.isIntersecting && !stopped) readMore(entry.target.getAttribute("data-more"));
		}, { root: scroller, rootMargin: "0px 0px 400px 0px" });
		moreWatch.disconnect();
		for (const el of box.querySelectorAll("[data-more]")) moreWatch.observe(el);
	}

	function readMore(key) {
		if (key === "groups") {
			const set = currentSet();
			if (set) moreGroups(set);
			return;
		}
		const at = key.indexOf(":");
		const kind = key.slice(0, at);
		const path = key.slice(at + 1);
		if (kind === "group") {
			const set = currentSet();
			if (set) moreInGroup(set, path);
			return;
		}
		const level = state.levels.get(path);
		if (!level) return;
		if (kind === "folders") moreFolders(level);
		else moreFiles(level);
	}

	/** Keeps the head of the tree under the tools, which stay at the top. */
	function measure() {
		const pin = box.querySelector(".xp-pin");
		const top = box.querySelector(".xp-top");
		const pinHeight = pin && !pin.hidden ? pin.offsetHeight || 0 : 0;
		box.style.setProperty("--xp-pin", `${pinHeight}px`);
		box.style.setProperty("--xp-head", `${pinHeight + (top?.offsetHeight || 0)}px`);
	}

	// ---------- Events ----------

	/** What a click or a key on an element of the preview does, by the first attribute it has. */
	const ACTIONS = [
		["[data-sort]", (el) => setSort(el.dataset.sort)],
		[".xp-clear", () => {
			const input = box.querySelector('input[name="find"]');
			input.value = "";
			clearTimeout(findTimer);
			setFind("");
			input.focus();
		}],
		["[data-set]", (el) => openSet(el.dataset.set)],
		["[data-all]", () => closeSet()],
		["[data-crumb]", (el) => crumb(el.getAttribute("data-crumb"))],
		["[data-up]", () => enterFolder(parentOf(state.phonePath))],
		["[data-group]", (el) => toggleGroup(el.getAttribute("data-group"))],
		["[data-folder]", (el) => {
			const path = el.getAttribute("data-folder");
			if (phone() && state.view === "tree") enterFolder(path);
			else toggleFolder(path);
		}],
		["[data-file]", (el) => toggleFile(el.getAttribute("data-file"))],
	];

	function act(target) {
		for (const [selector, run] of ACTIONS) {
			const el = target.closest?.(selector);
			if (el) {
				run(el);
				return;
			}
		}
	}

	box.addEventListener("click", (e) => {
		if (!stopped) act(e.target);
	});
	box.addEventListener("keydown", (e) => {
		if (stopped || (e.key !== "Enter" && e.key !== " ")) return;
		if (e.target?.getAttribute?.("role") !== "row") return;
		e.preventDefault();
		act(e.target);
	});

	return {
		stop() {
			if (stopped) return;
			stopped = true;
			controller.abort();
			clearTimeout(findTimer);
			summaryWatch?.disconnect();
			moreWatch?.disconnect();
			box.innerHTML = "";
		},
	};
}
