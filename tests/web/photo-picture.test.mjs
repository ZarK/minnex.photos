import assert from "node:assert/strict";
import test from "node:test";

import { Element, installDocument } from "./mini-dom.mjs";

// The picture of the photo view on a small document. A picture is an element of the document that loads from its
// address after a moment: the size each address answers with, or nothing when the engine cannot give it. An address
// can be held, to look at the photo view while it waits.
const body = installDocument();
const answers = new Map();
const holds = new Map();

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
		this.loaded = (holds.get(url) ?? Promise.resolve()).then(() => new Promise((resolve) => setTimeout(resolve, 0))).then(() => {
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
globalThis.fetch = async () => ({ status: 500, body: null });

const { createPicture } = await import("../../apps/web/src/photo/picture.mjs");

const thumb = (version) => `/api/app/minnex-items/m1/thumbnail?size=large&v=${version}`;
const display = (version) => `/api/app/minnex-items/m1/display?v=${version}`;
const settled = () => new Promise((resolve) => setTimeout(resolve, 10));
const hold = (url) => {
	let release;
	holds.set(url, new Promise((resolve) => (release = resolve)));
	return release;
};

/** A photo of 3:2 shown from its display picture, and what the picture tells the stage. */
async function shown() {
	answers.clear();
	holds.clear();
	answers.set(thumb("v1"), [1536, 1024]);
	answers.set(display("v1"), [3000, 2000]);
	const pic = new Element("div");
	body.append(pic);
	const shapes = [];
	const picture = createPicture(pic, { onShape: () => shapes.push(picture.aspect) });
	picture.show({ id: "m1", aspect: 1.5, version: "v1", video: false, motion: false, color: null }, { veiled: false, autoplay: false });
	await settled();
	const img = () => pic.querySelector(".pvphoto > img");
	assert.equal(img().src, display("v1"), "the display picture took the thumbnail's place");
	return { pic, picture, shapes, img, placeholder: () => pic.querySelector(".pv-placeholder") };
}

test("a turned photo whose new thumbnail cannot be read yet keeps its picture until the display picture, turned, takes its place", async () => {
	const { picture, shapes, img, placeholder } = await shown();
	const before = img();
	answers.set(display("v1t1"), [3000, 2000]);
	const release = hold(display("v1t1"));
	picture.retile({ quarterTurns: 1, thumbnailVersion: "v1t1" });
	await settled();
	assert.equal(img(), before, "the thumbnail that failed never took the photo's place");
	assert.ok(placeholder().hidden, "no placeholder shows between the photo and its turned picture");
	assert.equal(picture.stale, true, "the thumbnail is asked for again when the engine tells of a change");
	assert.deepEqual(shapes, [], "the photo keeps its shape while it waits");

	release();
	await settled();
	assert.equal(img().src, display("v1t1"));
	assert.ok(img().classList.contains("turned"), "the display picture is the file as it is, turned here");
	assert.deepEqual(shapes, [2000 / 3000], "the photo takes its turned shape with its turned picture");
	assert.equal(picture.stale, false);
	assert.ok(placeholder().hidden);
});

test("a turned photo's new thumbnail takes the picture's place once it is decoded, and its display picture follows", async () => {
	const { picture, shapes, img } = await shown();
	answers.set(thumb("v1t1"), [1024, 1536]);
	answers.set(display("v1t1"), [3000, 2000]);
	const release = hold(display("v1t1"));
	picture.retile({ quarterTurns: 1, thumbnailVersion: "v1t1" });
	await settled();
	assert.equal(img().src, thumb("v1t1"));
	assert.deepEqual(shapes, [1024 / 1536]);
	release();
	await settled();
	assert.equal(img().src, display("v1t1"));
	assert.deepEqual(shapes, [1024 / 1536], "the turned display picture has the shape of the turned thumbnail");
});

test("a blurred photo whose new thumbnail cannot be read keeps its picture and fetches nothing at full size", async () => {
	answers.clear();
	holds.clear();
	answers.set(thumb("v1"), [1536, 1024]);
	const pic = new Element("div");
	body.append(pic);
	const picture = createPicture(pic, { onShape() {} });
	picture.show({ id: "m1", aspect: 1.5, version: "v1", video: false, motion: false, color: null }, { veiled: true, autoplay: false });
	await settled();
	const before = pic.querySelector(".pvphoto > img");
	assert.equal(before.src, thumb("v1"));
	picture.retile({ quarterTurns: 1, thumbnailVersion: "v1t1" });
	await settled();
	assert.equal(pic.querySelector(".pvphoto > img"), before);
	assert.equal(picture.stale, true);
	// The engine tells of a change: the thumbnail is there now.
	answers.set(thumb("v2"), [1024, 1536]);
	picture.reload("v2");
	await settled();
	assert.equal(pic.querySelector(".pvphoto > img").src, thumb("v2"));
	assert.equal(picture.stale, false);
});

test("viewing a still photo on a disconnected drive shows the cached thumbnail with zero overlay", async (t) => {
	answers.clear();
	holds.clear();
	answers.set(thumb("v1"), [1536, 1024]);
	const prevFetch = globalThis.fetch;
	t.after(() => { globalThis.fetch = prevFetch; });
	globalThis.fetch = async () => ({
		ok: false,
		status: 404,
		headers: new Headers({ "content-type": "application/json" }),
		json: async () => ({ error: { code: "source_folder_not_connected", message: "The source folder of this file is not connected." } }),
		body: { cancel: async () => {} },
	});
	const pic = new Element("div");
	body.append(pic);
	const picture = createPicture(pic, { onShape() {} });
	picture.show({ id: "m1", aspect: 1.5, version: "v1", video: false, motion: false, color: null, notConnected: true }, { veiled: false, autoplay: false });
	await settled();
	assert.equal(pic.querySelector(".pvphoto > img").src, thumb("v1"), "cached large thumbnail stays shown");
	const note = pic.querySelector(".pv-picnote");
	assert.equal(note.hidden, true, "still photo shows zero offline overlay");
	assert.equal(note.textContent, "");
	picture.destroy();
	pic.remove();
});

test("playing a video on a disconnected drive shows a calm inline notice naming the drive instead of a format error", async (t) => {
	const prevFetch = globalThis.fetch;
	t.after(() => { globalThis.fetch = prevFetch; });
	const pic = new Element("div");
	body.append(pic);
	const picture = createPicture(pic, { onShape() {} });

	// Case 1: tile already reports notConnected when opening the video.
	picture.show({ id: "v1", aspect: 16 / 9, version: "v1", video: true, motion: false, color: null, notConnected: true }, { veiled: false, autoplay: true });
	const video = pic.querySelector("video.vmain");
	assert.equal(video.getAttribute("src"), null, "does not attempt to stream disconnected video");
	assert.equal(video.controls, undefined, "no broken player controls");
	const note = pic.querySelector(".pv-picnote");
	assert.equal(note.hidden, false);
	assert.equal(note.textContent, "Connect the drive to play this video");

	// Once detail arrives with the source folder name, the inline notice names it cleanly.
	picture.update({ fileCopies: [{ isShown: true, sourceFolderName: "Passport HD" }] }, { veiled: false });
	assert.equal(note.textContent, "Connect the drive (Passport HD) to play this video");

	// Case 2: drive unplugged after grid load -> video fires error -> probes /content -> calm offline notice.
	globalThis.fetch = async () => ({
		ok: false,
		status: 404,
		headers: new Headers({ "content-type": "application/json" }),
		json: async () => ({ error: { code: "source_folder_not_connected", message: "The source folder of this file is not connected." } }),
	});
	picture.show({ id: "v2", aspect: 16 / 9, version: "v1", video: true, motion: false, color: null, notConnected: false }, { veiled: false, autoplay: false });
	picture.update({ fileCopies: [{ isShown: true, sourceFolderName: "Backup Drive" }] }, { veiled: false });
	const liveVideo = pic.querySelector("video.vmain");
	for (const listener of liveVideo.listeners.get("error") ?? []) await listener({});
	await settled();
	assert.equal(pic.querySelector(".pv-picnote").hidden, false);
	assert.equal(pic.querySelector(".pv-picnote").textContent, "Connect the drive (Backup Drive) to play this video");

	// Case 3: genuine unsupported format error keeps the format notice.
	globalThis.fetch = async () => ({
		ok: false,
		status: 415,
		headers: new Headers({ "content-type": "application/json" }),
		json: async () => ({ error: { code: "preview_not_supported", message: "Unsupported format" } }),
	});
	picture.show({ id: "v3", aspect: 16 / 9, version: "v1", video: true, motion: false, color: null, notConnected: false }, { veiled: false, autoplay: false });
	const badVideo = pic.querySelector("video.vmain");
	for (const listener of badVideo.listeners.get("error") ?? []) await listener({});
	await settled();
	assert.equal(pic.querySelector(".pv-picnote").textContent, "This video format cannot be played here");

	// Case 4: veiled disconnected video stays silent until revealed, then shows calm offline notice.
	picture.show({ id: "v4", aspect: 16 / 9, version: "v1", video: true, motion: false, color: null, notConnected: true }, { veiled: true, autoplay: true });
	assert.equal(pic.querySelector(".pv-picnote").hidden, true, "veiled video shows nothing before reveal");
	picture.update({ fileCopies: [{ isShown: true, sourceFolderName: "Archive HD" }] }, { veiled: true });
	picture.reveal({ fileCopies: [{ isShown: true, sourceFolderName: "Archive HD" }] });
	assert.equal(pic.querySelector(".pv-picnote").hidden, false);
	assert.equal(pic.querySelector(".pv-picnote").textContent, "Connect the drive (Archive HD) to play this video");

	picture.destroy();
	pic.remove();
});
