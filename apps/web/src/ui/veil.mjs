// Sensitive photos stay veiled outside the Library too (FR-27, the blur default). Every photo a section or
// a sheet draws by its thumbnail address starts blurred, and is cleared once the engine says the library
// shows it as it is. A photo the library keeps out of sight (hidden, flagged while
// flagged photos are hidden, or showing a person the user hid) is not drawn at all: a blur would still say
// it exists. A section needs to do nothing for this: it draws its images, and this module looks at what
// appears. A section that deliberately shows a hidden person's own photos (their page) marks itself
// `data-unveiled`, and its photos are blurred or cleared as any other.
//
// A picture waits for its pixels on the photo's own colour, as the grid's tiles do, not on the page's beige. A
// section that draws photos by their ids gives each picture its address through `photoSrc`: the picture asks for its
// pixels only once the engine has said how the library shows the photo. A photo without a sensitivity check is one
// the engine says is blurred, or kept out of sight, as a flagged photo is under the user's setting: the veil knows no
// state of its own for it.
//
// What is drawn outside a section or a sheet (a hover card, a copy that follows a drag, a photo flying to
// its place) is drawn only when this module has cleared the photo: see `mayDraw` and `clearedIds`.
import { engine } from "../engine/index.mjs";
import { createLive } from "../shell/live.mjs";
import { esc } from "./format.mjs";

const PHOTO = /\/api\/app\/minnex-items\/([^/?]+)\/(?:thumbnail|display)/;
/** The attribute that keeps a picture's address while the photo may not be asked for its pixels. */
const HELD = "data-veil-src";
const BLOCK = 200;
const WAIT_MS = 30;
/** After a change in the library, how long the photos drawn wait before they are asked about again, together. */
const RECHECK_MS = 1500;
/** The longest a stream of changes (an import, a person confirming faces) delays that. */
const RECHECK_AT_MOST_MS = 5000;

/**
 * What is known about a photo: "clear" to show, "blur" stays blurred, "gone" is not drawn.
 */
const known = new Map();
/**
 * What was known before the library last changed: a photo drawn again shows as it was, not blurred for a moment,
 * while the engine is asked again; its answer marks it anew.
 */
let stale = new Map();
/** What the photos are asked of: the engine, unless the app gave another. */
let client = engine.client;
/** The colour of each photo known, for its picture to wait on. */
const colors = new Map();
const waiting = new Map();
const asking = new Set();
let timer = 0;

/** The minnex item id of a thumbnail or display address, or null. */
function idOf(src) {
	const id = PHOTO.exec(src ?? "")?.[1];
	return id ? decodeURIComponent(id) : null;
}

/** The address of a picture: the one it shows, or the one it holds until its photo may be asked for its pixels. */
const addressOf = (img) => img.getAttribute("src") || img.getAttribute(HELD);

/**
 * The attribute of a picture of a photo in a section, in place of its `src`: the picture asks for the photo's pixels
 * only once the veil knows how the library shows the photo. Any other address (a face's crop, which the engine serves only for
 * photos that may show) is the picture's `src` at once.
 * @param {string} url  a thumbnail or display address
 */
export const photoSrc = (url) => `${idOf(url) ? HELD : "src"}="${esc(url)}"`;

function look(img) {
	const minnexItemId = idOf(addressOf(img));
	if (!minnexItemId) return;
	if (known.has(minnexItemId)) {
		mark(img, known.get(minnexItemId));
		return;
	}
	// A picture that has not asked for its pixels yet waits for the engine's answer, not for what was known before.
	if (stale.has(minnexItemId) && img.getAttribute("src")) mark(img, stale.get(minnexItemId));
	const set = waiting.get(minnexItemId) ?? new Set();
	set.add(img);
	waiting.set(minnexItemId, set);
	if (!timer) timer = setTimeout(ask, WAIT_MS);
}

/** A picture whose photo may now be drawn asks for its pixels. */
function release(img) {
	const held = img.getAttribute(HELD);
	if (!held || img.getAttribute("src")) return;
	img.removeAttribute(HELD);
	img.setAttribute("src", held);
}

function mark(img, how) {
	const state = how === "gone" && img.closest("[data-unveiled]") ? "blur" : how;
	if (state !== "gone") release(img);
	const color = colors.get(idOf(addressOf(img)));
	if (color && state !== "gone" && !img.style.backgroundColor) img.style.backgroundColor = color;
	if (state !== "gone" && img.dataset.veilGone) {
		// Drawn again: the library shows it once more.
		delete img.dataset.veilGone;
		img.hidden = false;
		img.style.display = "";
		const frame = img.parentElement;
		if (frame?.dataset.veilGone) {
			delete frame.dataset.veilGone;
			frame.hidden = false;
			frame.style.display = "";
		}
	}
	if (state === "clear") {
		img.dataset.clear = "1";
		delete img.dataset.veiled;
		return;
	}
	delete img.dataset.clear;
	img.dataset.veiled = "1";
	if (state !== "gone") return;
	// Not drawn, and neither is a frame that holds nothing but this picture.
	img.dataset.veilGone = "1";
	img.hidden = true;
	img.style.display = "none";
	const frame = img.parentElement;
	if (frame && !frame.matches(".area, .app-modal, .app-modal-body") && frame.children.length === 1 && !frame.textContent.trim()) {
		frame.dataset.veilGone = "1";
		frame.hidden = true;
		frame.style.display = "none";
	}
}

/** The library changed: what is known goes stale. The photos drawn keep how they look until they are asked about again. */
function forget() {
	for (const [id, how] of known) stale.set(id, how);
	known.clear();
}

/** Whether a picture is in a section that is in front, or in a sheet: the pictures of the sections behind it are not asked about. */
function inSight(img) {
	const area = img.closest(".area");
	return !area || !area.hidden;
}

/** Asks about the photos drawn that are in sight, again, together; a section that was out of sight is looked at when it comes back. */
function recheck() {
	stale = new Map([...stale].filter(([id]) => !known.has(id)));
	for (const img of document.querySelectorAll(":is(.area, .app-modal) img")) if (inSight(img)) look(img);
}

/**
 * What the library says of a tile: drawn as it is ("clear"), blurred ("blur") or not drawn at all ("gone"). The one
 * rule of what a picture of a photo outside the Library shows.
 * @param {{ veiled?: boolean, blurred?: boolean } | null | undefined} tile  null: not known
 */
export function photoState(tile) {
	if (!tile || tile.veiled) return "gone";
	return tile.blurred ? "blur" : "clear";
}

/** Asks the engine about photos not known yet. What cannot be asked about stays veiled and is asked about again later. */
async function learn(ids) {
	for (let at = 0; at < ids.length; at += BLOCK) {
		const block = ids.slice(at, at + BLOCK);
		let tiles;
		try {
			tiles = (await client.post("/library/tiles", { minnexItemIds: block })).tiles ?? [];
		} catch {
			continue;
		}
		const states = new Map(tiles.map((tile) => [tile.minnexItemId, photoState(tile)]));
		for (const tile of tiles) if (tile.tileColor && !tile.veiled) colors.set(tile.minnexItemId, tile.tileColor);
		// A photo the library does not return is not drawn.
		for (const id of block) known.set(id, states.get(id) ?? "gone");
	}
}

async function ask() {
	timer = 0;
	const ids = [...waiting.keys()].filter((id) => !asking.has(id));
	for (const id of ids) asking.add(id);
	await learn(ids);
	for (const id of ids) {
		asking.delete(id);
		stale.delete(id);
		const how = known.get(id);
		if (how) for (const img of waiting.get(id) ?? []) mark(img, how);
		waiting.delete(id);
	}
	if (waiting.size > 0 && !timer) timer = setTimeout(ask, WAIT_MS);
}

/**
 * Whether a photo may be drawn as it is where no veil can reach (a drag copy, a flying photo): only when
 * it was already cleared. Takes a minnex item id or a thumbnail address.
 */
export function mayDraw(idOrUrl) {
	const id = idOf(idOrUrl) ?? idOrUrl;
	return (known.get(id) ?? stale.get(id)) === "clear";
}

/**
 * The photos of `ids` that may be drawn as they are, asking the engine about those not known yet. With `again`, the
 * photos not cleared yet are asked about again too: one the library has cleared meanwhile is cleared here too.
 */
export async function clearedIds(ids, again = false) {
	const unknown = [...new Set(ids)].filter((id) => (again ? known.get(id) !== "clear" : !known.has(id)));
	if (unknown.length > 0) await learn(unknown);
	return new Set(ids.filter((id) => known.get(id) === "clear"));
}

/** The colour a photo's picture waits on, once known: its id or its picture's address. */
export function colorOf(idOrUrl) {
	return colors.get(idOf(idOrUrl) ?? idOrUrl) ?? null;
}

/** The picture addresses of `urls` that may be drawn as they are; an address of no photo is kept. */
export async function clearedUrls(urls) {
	const ids = urls.map(idOf);
	const cleared = await clearedIds(ids.filter(Boolean));
	return urls.filter((url, at) => !ids[at] || cleared.has(ids[at]));
}

/**
 * Watches everything sections and sheets draw. Called once, by the app.
 * @param {{ events?: { on: Function }, client?: { post: Function } }} [options]  the engine's, unless given
 */
export function mountVeil({ events = engine.events, client: source = engine.client } = {}) {
	client = source;
	const scan = (node) => {
		if (node.nodeType !== 1) return;
		if (node.tagName === "IMG") look(node);
		else for (const img of node.querySelectorAll?.("img") ?? []) look(img);
	};
	new MutationObserver((changes) => {
		for (const change of changes) {
			// The Library's grid and photo view veil their own photos; only sections and sheets are looked at.
			if (change.type === "attributes") {
				if (change.target.closest(".area, .app-modal")) look(change.target);
			}
			else for (const node of change.addedNodes) if (node.parentElement?.closest(".area, .app-modal") || node.matches?.(".area, .app-modal")) scan(node);
		}
	}).observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ["src", HELD] });
	// A decision about a photo changes what may be shown. What is known goes stale at once; the pictures are asked
	// about together once the changes of a burst have come.
	createLive(events, ["intent.applied", "library.changed"], recheck, {
		quietMs: RECHECK_MS,
		everyMs: RECHECK_AT_MOST_MS,
		matters: () => {
			forget();
			return true;
		},
	});
	// A section that was behind comes to the front: its pictures are asked about if they went stale meanwhile.
	document.addEventListener("area-shown", (event) => {
		for (const img of event.detail?.el?.querySelectorAll?.("img") ?? []) look(img);
	});
}
