import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { click, Element, installDocument } from "./mini-dom.mjs";

// The edited versions of the photo shown: the picture takes a version in the photo's place, labelled, and gives the photo
// back in one step; the strip lists the versions the engine answers with, chooses one, and removes one with an undo.
const body = installDocument();
const answers = new Map();
const calls = [];
let versionsOfPhoto = [];
/** What the engine says of whether the photo can be edited. */
let editability = {};

class Picture extends Element {
	constructor() {
		super("img");
		Object.assign(this, { complete: false, naturalWidth: 0, naturalHeight: 0, onload: null, onerror: null, address: "", loaded: null });
	}

	get src() {
		return this.address;
	}

	set src(url) {
		this.address = url;
		if (!url) return;
		this.loaded = new Promise((resolve) => setTimeout(resolve, 0)).then(() => {
			if (this.address !== url) return false;
			const size = answers.get(url);
			this.complete = true;
			if (size) [this.naturalWidth, this.naturalHeight] = size;
			(size ? this.onload : this.onerror)?.();
			return Boolean(size);
		});
	}

	decode() {
		return this.loaded.then((drawn) => {
			if (!drawn) throw new Error("The picture cannot be decoded");
		});
	}
}
globalThis.Image = Picture;
globalThis.fetch = async (url, options = {}) => {
	calls.push({ url, method: options.method ?? "GET", body: options.body ? JSON.parse(options.body) : null });
	const json = (data) => ({ ok: true, status: 200, headers: new Map([["content-type", "application/json"]]), json: async () => data });
	if (String(url).endsWith("/derivatives")) return json({ derivatives: versionsOfPhoto, ...editability });
	if (String(url).endsWith("/intent/derivatives.delete")) return json({ changeSetId: "cs_delete" });
	if (String(url).endsWith("/intent/undo")) return json({ revert: { reverted: 1 } });
	return { ok: false, status: 500, headers: new Map(), json: async () => ({}) };
};

const { createPicture } = await import("../../apps/web/src/photo/picture.mjs");
const { createVersions } = await import("../../apps/web/src/photo/versions.mjs");

const thumb = "/api/app/minnex-items/m1/thumbnail?size=large&v=v1";
const display = "/api/app/minnex-items/m1/display?v=v1";
const settled = () => new Promise((resolve) => setTimeout(resolve, 15));

const version = (id, width = 2000, height = 3000) => ({
	id,
	minnexItemId: "m1",
	recipe: { ops: [{ op: "exposure", ev: 1 }] },
	width,
	height,
	fileUrl: `/api/app/derivatives/${id}/file?v=abc`,
	thumbnailUrl: `/api/app/derivatives/${id}/thumb?v=abc`,
});

async function shown({ veiled = false } = {}) {
	answers.clear();
	answers.set(thumb, [1536, 1024]);
	answers.set(display, [3000, 2000]);
	answers.set(version("d1").fileUrl, [2000, 3000]);
	answers.set(version("d2", 1500, 1000).fileUrl, [1500, 1000]);
	const pic = new Element("div");
	body.append(pic);
	const picture = createPicture(pic, { onShape() {} });
	picture.show({ id: "m1", aspect: 1.5, version: "v1", video: false, motion: false, color: null }, { veiled, autoplay: false });
	await settled();
	return { pic, picture, img: () => pic.querySelector(".pvphoto > img") };
}

test("a version takes the photo's place with its label, in its own shape, and the photo comes back in one step", async () => {
	const { pic, picture, img } = await shown();
	assert.equal(img().src, display);
	assert.equal(picture.aspect, 1.5);
	picture.showVersion({ url: version("d1").fileUrl, width: 2000, height: 3000 });
	await settled();
	assert.equal(img().src, version("d1").fileUrl, "the version is the picture");
	assert.ok(Math.abs(picture.aspect - 2 / 3) < 1e-9, "the photo takes the shape of the version");
	assert.equal(picture.version.width, 2000);
	assert.ok(pic.querySelector(".picbox").classList.contains("edited"));
	assert.match(pic.querySelector(".pv-edited").textContent, /Edited/);
	assert.ok(pic.querySelector("[data-version-original]"), "and says how to get the photo back");
	picture.showVersion(null);
	await settled();
	await settled();
	assert.equal(img().src, display, "the photo's own picture is back");
	assert.equal(picture.aspect, 1.5);
	assert.equal(picture.version, null);
	assert.equal(pic.querySelector(".pv-edited"), null);
	assert.ok(!pic.querySelector(".picbox").classList.contains("edited"));
});

test("a blurred photo does not fetch its version until the photo is shown", async () => {
	const { pic, picture, img } = await shown({ veiled: true });
	picture.showVersion({ url: version("d1").fileUrl, width: 2000, height: 3000 });
	await settled();
	assert.notEqual(img().src, version("d1").fileUrl, "the version waits behind the blur");
	assert.equal(pic.querySelector(".pv-edited"), null);
	picture.reveal(null);
	await settled();
	assert.equal(img().src, version("d1").fileUrl, "once the user asks, the version shows");
	assert.ok(pic.querySelector(".pv-edited"));
});

test("a version that cannot be shown leaves the photo as it is and says so", async () => {
	const { pic, picture, img } = await shown();
	picture.showVersion({ url: "/api/app/derivatives/gone/file?v=x", width: 10, height: 10 });
	await settled();
	assert.equal(img().src, display);
	assert.match(pic.querySelector(".pv-picnote").textContent, /edited version cannot be shown/);
});

function strip(options = {}) {
	const el = new Element("div");
	el.hidden = true;
	body.append(el);
	const shownVersions = [];
	const statuses = [];
	const picture = { showVersion: (next) => shownVersions.push(next) };
	const edits = [];
	const told = [];
	const plays = [];
	const versions = createVersions(el, { picture, veiled: () => options.veiled === true, onChange() {}, onEdit: (item) => edits.push(item.id), onPlay: (item) => plays.push(item.id), onStatus: (message, undo) => statuses.push({ message, undo }), onEditable: () => told.push(versions.editable) });
	return { el, versions, shownVersions, statuses, edits, told, plays };
}

test("a blurred photo shows the version chosen under its blur, as it shows itself", async () => {
	const { pic, picture, img } = await shown();
	picture.showVersion({ url: version("d1").fileUrl, width: 2000, height: 3000 });
	await settled();
	assert.equal(img().src, version("d1").fileUrl);
	picture.veil();
	await settled();
	const box = pic.querySelector(".picbox");
	assert.ok(box.classList.contains("veiled"), "blurred again, the photo's box is the blurred one");
	assert.equal(img().src, version("d1").fileUrl, "and the version is the picture in it, under the blur");
	const css = readFileSync(new URL("../../apps/web/src/photo/photo.css", import.meta.url), "utf8");
	assert.match(css, /\.picbox\.veiled \.pvphoto > img[^{]*\{[^}]*filter: blur\(/, "the blur of the photo's box is drawn on whatever picture is in it");
	const strips = readFileSync(new URL("../../apps/web/src/photo/edit.css", import.meta.url), "utf8");
	assert.match(strips, /\.pv-versions\.veiled img \{[^}]*filter: blur\(/, "and on the thumbnails of the strip");
});

test("the engine says whether the photo can be edited, and the view is told", async () => {
	versionsOfPhoto = [];
	editability = { editable: false, notEditable: "Animated pictures cannot be edited." };
	const { versions, told } = strip();
	assert.equal(versions.editable, null, "not known before the engine answers");
	versions.show("m1");
	await settled();
	assert.equal(versions.editable, false);
	assert.deepEqual(told, [false]);
	editability = {};
	versions.show("m2");
	assert.equal(versions.editable, null, "another photo is not known until it is read");
	await settled();
	assert.equal(versions.editable, true, "an engine that says nothing more means it can be edited");
});

test("every target of the edit for a finger is 44 pixels at least", () => {
	const edit = readFileSync(new URL("../../apps/web/src/photo/edit.css", import.meta.url), "utf8");
	const photo = readFileSync(new URL("../../apps/web/src/photo/photo.css", import.meta.url), "utf8");
	const coarse = [...edit.matchAll(/@media \(pointer: coarse\) \{([^@]*?)\}\s*\n/g)].map((match) => match[1]).join("\n");
	for (const owner of [".pe-sheet", ".viewer .pv-edited", ".viewer .pv-versions"]) {
		assert.ok(coarse.includes(`${owner} { --pe-hit: 2.75rem; }`), `${owner} takes 44 pixels on a touch screen`);
	}
	assert.match(edit, /\.pe-h::after \{[^}]*inset: calc\(\(var\(--h\) - var\(--pe-hit\)\) \/ 2\)/, "a handle's target is --pe-hit across");
	assert.match(edit, /\.pe-stage \{[^}]*padding: calc\(var\(--pe-hit\) \/ 2 \+ 0\.5rem\)/, "and the stage has room for the half of it outside the crop");
	assert.doesNotMatch(edit.match(/\.pe-frame \{[^}]*\}/)[0], /overflow/, "the frame does not clip the handles");
	assert.match(edit.match(/\.pe-clip \{[^}]*\}/)[0], /overflow: hidden/, "the picture and its shade are clipped instead");
	assert.match(edit, /\.pv-edited button \{[^}]*min-height: var\(--pe-hit\)/);
	assert.match(edit, /\.pv-ver-acts button \{[^}]*min-height: var\(--pe-hit\)/, "Edit again and Delete");
	assert.match(photo, /\.pv-dock > \* \{ flex: none; \}/, "no control of the dock is squeezed under 44 pixels");
	assert.match(photo, /\.pv-dock \.pv-tb \{ width: 2\.75rem; height: 2\.75rem;/);
	const zOf = (css, selector) => Number(css.match(new RegExp(`${selector.replace(/[.*]/g, "\\$&")} \\{[^}]*z-index: (\\d+)`))[1]);
	assert.ok(zOf(edit, ".viewer .pv-edited") > zOf(photo, ".pv-caption"), "Show original stands over the caption, never under it");
});

test("the strip lists the versions of the photo and shows none until one is chosen", async () => {
	versionsOfPhoto = [version("d2", 1500, 1000), version("d1")];
	const { el, versions, shownVersions } = strip();
	assert.equal(el.hidden, true);
	versions.show("m1");
	await settled();
	assert.equal(el.hidden, false);
	assert.match(el.textContent, /Edited versions/);
	assert.equal(el.querySelectorAll(".pv-ver-item").length, 2);
	assert.equal(el.querySelector('[data-pick=""]').getAttribute("aria-pressed"), "true", "the original is the one shown");
	assert.equal(shownVersions.at(-1), null);
	await click(el.querySelector('[data-pick="d1"]'));
	assert.deepEqual(shownVersions.at(-1), { url: version("d1").fileUrl, width: 2000, height: 3000 });
	assert.equal(el.querySelector('[data-pick="d1"]').getAttribute("aria-pressed"), "true");
	assert.match(el.querySelector('[data-pick="d1"]').textContent, /Edited/);
	versions.original();
	assert.equal(shownVersions.at(-1), null, "Show original is one step");
	assert.equal(el.querySelector('[data-pick=""]').getAttribute("aria-pressed"), "true");
});

test("the version chosen is kept for the photo through the visit and a photo with none shows no strip", async () => {
	versionsOfPhoto = [version("d1")];
	const { el, versions, shownVersions } = strip();
	versions.show("m1");
	await settled();
	await click(el.querySelector('[data-pick="d1"]'));
	versionsOfPhoto = [];
	versions.show("m2");
	await settled();
	assert.equal(el.hidden, true, "a photo without versions has no strip");
	versionsOfPhoto = [version("d1")];
	versions.show("m1");
	await settled();
	assert.equal(shownVersions.at(-1)?.url, version("d1").fileUrl, "the photo shows the version chosen for it");
});

test("a photo blurred shows its versions blurred", async () => {
	versionsOfPhoto = [version("d1")];
	const { el, versions } = strip({ veiled: true });
	versions.show("m1");
	await settled();
	assert.ok(el.classList.contains("veiled"));
});

test("Edit again opens the editor on that version", async () => {
	versionsOfPhoto = [version("d1"), version("d2", 1500, 1000)];
	const { el, versions, edits } = strip();
	versions.show("m1");
	await settled();
	await click(el.querySelector('[data-again="d2"]'));
	assert.deepEqual(edits, ["d2"]);
});

test("deleting a version says so with an undo that gives it back", async () => {
	versionsOfPhoto = [version("d1"), version("d2", 1500, 1000)];
	const { el, versions, statuses, shownVersions } = strip();
	versions.show("m1");
	await settled();
	await click(el.querySelector('[data-pick="d2"]'));
	calls.length = 0;
	versionsOfPhoto = [version("d1")];
	await click(el.querySelector('[data-delete="d2"]'));
	await settled();
	const removal = calls.find((call) => call.url.endsWith("/intent/derivatives.delete"));
	assert.deepEqual(removal.body, { targets: ["d2"], payload: {}, surface: "photo_view" });
	assert.equal(el.querySelectorAll(".pv-ver-item").length, 1, "the version is gone from the strip");
	assert.equal(shownVersions.at(-1), null, "and the photo shows its original");
	assert.equal(statuses.at(-1).message, "Edited version removed.");
	versionsOfPhoto = [version("d1"), version("d2", 1500, 1000)];
	await statuses.at(-1).undo();
	assert.deepEqual(calls.find((call) => call.url.endsWith("/intent/undo")).body, { payload: { changeSetId: "cs_delete" }, surface: "photo_view" });
	assert.equal(el.querySelectorAll(".pv-ver-item").length, 2, "undo gives it back");
});

const GENERATED = "Generated by Studio — not checked";
const studioVersion = (id, extra = {}) => ({ ...version(id, 60, 40), kind: "studio", generated: true, check: "not_checked", label: GENERATED, format: "png", ...extra });

test("a version Studio made is labelled as generated and not checked, in the strip and on the photo, and cannot be edited again", async () => {
	versionsOfPhoto = [studioVersion("s1"), version("d1")];
	const { el, versions, shownVersions } = strip();
	versions.show("m1");
	await settled();
	assert.equal(el.querySelector('[data-pick="s1"]').getAttribute("aria-label"), "Edited version 2, generated by Studio, not checked");
	assert.match(el.querySelector('[data-pick="s1"]').textContent, /Studio/, "a tag on its thumbnail");
	assert.equal(el.querySelector('[data-again="s1"]'), null, "Edit again edits what Photos made, not what Studio made");
	assert.ok(el.querySelector('[data-again="d1"]'));
	assert.ok(el.querySelector('[data-delete="s1"]'), "but it can be deleted");
	assert.match(el.querySelector(".pv-ver-note").textContent, /Generated by Studio — not checked\./);
	assert.match(el.querySelector(".pv-ver-note").textContent, /Generated by Minnex Studio \(not yet indexed\)\. It stays out of the Library and is hidden whenever this photo is\./);
	await click(el.querySelector('[data-pick="s1"]'));
	assert.equal(shownVersions.at(-1).label, GENERATED, "the photo carries the label");
	assert.equal(versions.current.generated, true, "and the view knows that what is shown was generated");
	await click(el.querySelector('[data-pick="d1"]'));
	assert.equal("label" in shownVersions.at(-1), false, "a version Photos made carries none");

	versionsOfPhoto = [version("d1")];
	versions.show("m2");
	await settled();
	assert.equal(el.querySelector(".pv-ver-note"), null, "no note where nothing was generated");
});

test("an animation is played in a sheet and does not take the photo's place", async () => {
	versionsOfPhoto = [studioVersion("v1", { format: "mp4" })];
	const { el, versions, shownVersions, plays } = strip();
	versions.show("m1");
	await settled();
	const button = el.querySelector('[data-play="v1"]');
	assert.equal(button.getAttribute("aria-label"), "Play Edited version 1, generated by Studio, not checked");
	assert.match(button.textContent, /Video/);
	assert.equal(el.querySelector('[data-pick="v1"]'), null);
	const before = shownVersions.length;
	await click(button);
	assert.deepEqual(plays, ["v1"]);
	assert.equal(shownVersions.length, before, "the photo keeps its picture");
});

test("the photo's label says what Studio made when a generated version is shown", async () => {
	const { pic, picture } = await shown();
	picture.showVersion({ url: version("d1").fileUrl, width: 2000, height: 3000, label: GENERATED });
	await settled();
	assert.equal(pic.querySelector(".pv-edited span").textContent, GENERATED);
	assert.ok(pic.querySelector("[data-version-original]"), "and Show original is there");
});

test("every target of the Studio sheet for a finger is 44 pixels at least", () => {
	const css = readFileSync(new URL("../../apps/web/src/photo/studio.css", import.meta.url), "utf8");
	assert.match(css, /@media \(pointer: coarse\) \{ \.st-sheet \{ --st-hit: 2\.75rem; \} \}/, "the sheet takes 44 pixels on a touch screen");
	for (const rule of [/\.st-tool > button \{[^}]*min-height: var\(--st-hit\)/, /\.st-sheet \.btn \{ min-height: var\(--st-hit\)/, /\.st-field input\[type="range"\] \{[^}]*height: var\(--st-hit\)/, /\.st-dir \.seg button \{[^}]*min-height: var\(--st-hit\)/, /\.st-base label \{[^}]*min-height: var\(--st-hit\)/]) {
		assert.match(css, rule);
	}
	assert.match(css, /@media \(max-width: 760px\) \{\s*\.st-cols \{ grid-template-columns: minmax\(0, 1fr\); \}/, "on a phone the tools and the work stand one above the other");
});

test("a version just saved takes the photo's place, and an animation just saved does not and is answered to be played", async () => {
	versionsOfPhoto = [version("d1")];
	const { versions, shownVersions } = strip();
	versions.show("m1");
	await settled();
	versionsOfPhoto = [studioVersion("s2"), version("d1")];
	const saved = await versions.saved("s2");
	assert.equal(saved.id, "s2");
	assert.equal(shownVersions.at(-1).label, GENERATED, "a picture is chosen, with its label");
	versionsOfPhoto = [studioVersion("v2", { format: "mp4" }), studioVersion("s2"), version("d1")];
	const animation = await versions.saved("v2");
	assert.equal(animation.format, "mp4");
	assert.equal(versions.current.id, "s2", "the photo keeps the picture it showed");
});
