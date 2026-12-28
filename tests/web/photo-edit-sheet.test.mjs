import assert from "node:assert/strict";
import test from "node:test";

import { click, Element, installDocument } from "./mini-dom.mjs";

// The editor sheet on a small document: the engine's preview is asked for after a rest and only for the turn and the
// exposure, a newer ask cancels the older, the crop box is the page's own, and saving sends the whole recipe.
const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };
let blobs = 0;
const revoked = new Set();
globalThis.URL.createObjectURL = () => `blob:preview-${++blobs}`;
globalThis.URL.revokeObjectURL = (url) => revoked.add(url);
globalThis.Blob = class { constructor(parts) { this.parts = parts; } };

class Picture extends Element {
	constructor() {
		super("img");
		Object.assign(this, { naturalWidth: 3000, naturalHeight: 2000, onload: null, onerror: null });
	}

	set src(url) {
		this.address = url;
		setTimeout(() => this.onload?.(), 0);
	}

	get src() {
		return this.address;
	}
}
globalThis.Image = Picture;

const requests = [];
/**
 * While set, the engine holds its answers until a test lets them go: the previews in `heldPreviews`, a save in
 * `heldSave`. With `lateAnswers` a preview that was cancelled still answers, as a browser can when the answer was
 * already on its way, to show that the sheet does not take it.
 */
const hold = { previews: false, save: false, lateAnswers: false };
const heldPreviews = [];
let heldSave = null;
globalThis.fetch = async (url, options = {}) => {
	const body = options.body ? JSON.parse(options.body) : null;
	const call = { url, body, signal: options.signal, aborted: false };
	requests.push(call);
	options.signal?.addEventListener("abort", () => {
		call.aborted = true;
	});
	if (String(url).endsWith("/edit-preview")) {
		await new Promise((resolve) => {
			if (hold.previews) heldPreviews.push(resolve);
			else setTimeout(resolve, 0);
		});
		if (call.aborted && !hold.lateAnswers) throw new DOMException("aborted", "AbortError");
		return { ok: true, status: 200, headers: new Map([["content-type", "image/jpeg"]]), arrayBuffer: async () => new ArrayBuffer(4) };
	}
	if (hold.save) await new Promise((resolve) => { heldSave = resolve; });
	return { ok: true, status: 200, headers: new Map([["content-type", "application/json"]]), json: async () => ({ changeSetId: "cs_1", created: { derivativeId: "derivative_new" } }) };
};

const { openEditor } = await import("../../apps/web/src/photo/edit-sheet.mjs");
const settled = (ms = 260) => new Promise((resolve) => setTimeout(resolve, ms));

function open(options = {}) {
	const statuses = [];
	const saved = [];
	const modal = openEditor({ minnexItemId: "m1", original: { width: 3000, height: 2000 }, aspect: 1.5, onStatus: (message, undo) => statuses.push({ message, undo }), onSaved: (what) => saved.push(what), ...options });
	return { modal, statuses, saved, el: modal.el };
}

test("the editor asks for the original first, then for the turn and the exposure only, once the sliders rest", async () => {
	requests.length = 0;
	const { el, modal } = open();
	await settled();
	const previews = () => requests.filter((call) => call.url.endsWith("/photos/m1/edit-preview"));
	assert.deepEqual(previews()[0].body, { recipe: { ops: [] } }, "the original is the first picture");
	await click(el.querySelector('[data-turn="1"]'));
	await settled();
	assert.deepEqual(previews().at(-1).body, { recipe: { ops: [{ op: "rotate", quarterTurns: 1, degrees: 0 }] } });
	modal.close();
});

test("a newer change cancels the preview still being made", async () => {
	requests.length = 0;
	const { el, modal } = open();
	await settled();
	const before = requests.length;
	const slider = el.querySelector('[data-slider="ev"]');
	slider.value = "1";
	for (const listener of slider.listeners.get("input") ?? []) listener({});
	await new Promise((resolve) => setTimeout(resolve, 200));
	const first = requests[before];
	assert.ok(first, "the first change was asked for after its rest");
	slider.value = "2";
	for (const listener of slider.listeners.get("input") ?? []) listener({});
	await settled();
	assert.ok(first.aborted || requests.length > before + 1, "the older ask was cancelled or superseded");
	const last = requests.filter((call) => call.url.endsWith("/edit-preview")).at(-1);
	assert.deepEqual(last.body.recipe.ops, [{ op: "exposure", ev: 2 }]);
	modal.close();
});

test("a crop is not sent for a preview, and saving sends the turn, the crop and the exposure in that order", async () => {
	requests.length = 0;
	const { el, modal, statuses, saved } = open();
	await settled();
	assert.equal(el.querySelector('[data-save="new"]').disabled, true, "nothing changed, nothing to save");
	await click(el.querySelector('[data-aspect="1:1"]'));
	const previewsAfterCrop = requests.filter((call) => call.url.endsWith("/edit-preview")).length;
	await settled();
	assert.equal(requests.filter((call) => call.url.endsWith("/edit-preview")).length, previewsAfterCrop, "the crop is drawn here and asks the engine for nothing");
	const slider = el.querySelector('[data-slider="ev"]');
	slider.value = "0.5";
	for (const listener of slider.listeners.get("input") ?? []) listener({});
	await click(el.querySelector('[data-turn="-1"]'));
	await settled();
	const saveButton = el.querySelector('[data-save="new"]');
	assert.equal(saveButton.disabled, false);
	await click(saveButton);
	await settled(30);
	const create = requests.find((call) => String(call.url).endsWith("/intent/derivatives.create"));
	assert.deepEqual(create.body.targets, ["m1"]);
	assert.equal(create.body.surface, "photo_view");
	assert.deepEqual(create.body.payload.recipe.ops.map((op) => op.op), ["rotate", "crop", "exposure"]);
	assert.equal(create.body.payload.recipe.ops[0].quarterTurns, 3);
	assert.equal(create.body.payload.recipe.ops[2].ev, 0.5);
	assert.equal(create.body.payload.replaces, undefined);
	assert.deepEqual(saved, [{ derivativeId: "derivative_new", changeSetId: "cs_1", replaced: false }]);
	assert.equal(statuses[0].message, "Edited version saved.");
	assert.equal(typeof statuses[0].undo, "function", "with an undo");
	void modal;
});

test("editing a version again starts from its recipe and can replace it", async () => {
	requests.length = 0;
	const version = { id: "derivative_old", recipe: { ops: [{ op: "rotate", quarterTurns: 1, degrees: 2 }, { op: "crop", x: 0.1, y: 0.1, w: 0.5, h: 0.5 }, { op: "exposure", ev: -1 }] } };
	const { el, saved } = open({ version });
	await settled();
	assert.equal(el.querySelector('[data-slider="ev"]').value, "-1");
	assert.equal(el.querySelector('[data-slider="straighten"]').value, "2");
	assert.match(el.querySelector('[data-out="ev"]').textContent, /1\.0 EV/);
	const preview = requests.find((call) => call.url.endsWith("/edit-preview"));
	assert.deepEqual(preview.body.recipe.ops, [{ op: "rotate", quarterTurns: 1, degrees: 2 }, { op: "exposure", ev: -1 }], "the preview is the version without its crop");
	await click(el.querySelector('[data-save="replace"]'));
	await settled(30);
	const create = requests.find((call) => String(call.url).endsWith("/intent/derivatives.create"));
	assert.equal(create.body.payload.replaces, "derivative_old");
	assert.equal(saved[0].replaced, true);
	assert.deepEqual(create.body.payload.recipe.ops[1], { op: "crop", x: 0.1, y: 0.1, w: 0.5, h: 0.5 });
});

test("the sheet names its tools in plain words", async () => {
	const { el, modal } = open();
	await settled(20);
	const text = el.textContent;
	for (const word of ["Edit", "Crop", "Rotate", "Exposure", "Straighten", "Free", "Original", "1:1", "4:3", "3:2", "16:9", "4:5", "Save as new version", "Cancel"]) {
		assert.ok(text.includes(word), `${word} is on the sheet`);
	}
	assert.equal(el.querySelector('[data-save="replace"]'), null, "a new edit has nothing to replace");
	assert.equal(el.querySelectorAll("[data-handle]").length, 8);
	modal.close();
	assert.equal(el.isConnected, false, "a sheet with nothing changed closes at once");
});

function slide(el, name, value) {
	const slider = el.querySelector(`[data-slider="${name}"]`);
	slider.value = String(value);
	for (const listener of slider.listeners.get("input") ?? []) listener({});
}

function press(target, key) {
	const event = { key, target, shiftKey: false, ctrlKey: false, metaKey: false, altKey: false, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; } };
	for (let node = target; node; node = node.parentElement) {
		for (const listener of node.listeners.get("keydown") ?? []) listener(event);
	}
	return event;
}

test("a preview still on its way when the picture is back where it was is cancelled and never shown", async () => {
	requests.length = 0;
	const { el } = open();
	await settled();
	const shown = el.querySelector(".pe-img").src;
	hold.previews = true;
	hold.lateAnswers = true;
	slide(el, "ev", 1);
	await settled();
	const late = requests.filter((call) => call.url.endsWith("/edit-preview")).at(-1);
	assert.deepEqual(late.body.recipe.ops, [{ op: "exposure", ev: 1 }], "the change was asked for");
	slide(el, "ev", 0);
	await settled();
	assert.equal(late.aborted, true, "back where it was, the preview on its way is cancelled");
	assert.equal(requests.filter((call) => call.url.endsWith("/edit-preview")).at(-1), late, "and nothing new is asked for: the picture shown is the one wanted");
	for (const resolve of heldPreviews.splice(0)) resolve();
	hold.previews = false;
	await settled();
	hold.lateAnswers = false;
	assert.equal(el.querySelector(".pe-img").src, shown, "its late answer does not take the picture's place");
	assert.equal(el.querySelector('[data-out="ev"]').textContent, "0.0 EV");
	assert.equal(el.querySelector('[data-save="new"]').disabled, true, "nothing changed, nothing to save");
	await click(el.querySelector("[data-modal-close]"));
	assert.equal(el.isConnected, false);
});

test("every picture made for a preview lets its bytes go: a shown one when the next takes its place, the rest at once", async () => {
	revoked.clear();
	const before = blobs;
	const { el, modal } = open();
	await settled();
	slide(el, "ev", 1);
	await new Promise((resolve) => setTimeout(resolve, 190));
	slide(el, "ev", 2);
	await settled();
	slide(el, "ev", 0.5);
	await settled();
	const made = Array.from({ length: blobs - before }, (_, index) => `blob:preview-${before + index + 1}`);
	const shown = el.querySelector(".pe-img").src;
	assert.ok(made.length >= 3, "several previews were made");
	assert.deepEqual(made.filter((url) => !revoked.has(url)), [shown], "only the picture shown keeps its bytes");
	modal.close();
	await click(el.querySelector("[data-discard]"));
	assert.ok(made.every((url) => revoked.has(url)), "and it lets them go when the sheet closes");
});

test("closing with changes not saved asks first, with Keep editing in focus; Discard closes", async () => {
	const { el, modal } = open();
	await settled();
	slide(el, "ev", 1.5);
	modal.close();
	assert.equal(el.isConnected, true, "Escape, a click outside or Cancel does not lose the edit");
	const ask = el.querySelector(".pe-confirm");
	assert.equal(ask.hidden, false);
	assert.match(ask.textContent, /Discard your changes\?/);
	assert.equal(document.activeElement, el.querySelector("[data-keep]"), "Keep editing has the focus");
	assert.equal(el.querySelector(".pe-acts").hidden, true);
	await click(el.querySelector("[data-keep]"));
	assert.equal(ask.hidden, true, "Keep editing goes back to the edit");
	assert.equal(el.querySelector('[data-out="ev"]').textContent, "+1.5 EV", "as it was");
	await click(el.querySelector("[data-modal-close]"));
	assert.equal(ask.hidden, false, "Cancel asks too");
	modal.close();
	assert.equal(ask.hidden, true, "asked to close again while asking, the sheet stays with the edit");
	modal.close();
	await click(el.querySelector("[data-discard]"));
	assert.equal(el.isConnected, false, "Discard closes the sheet");
});

test("a sheet that is saving does not close, and its Cancel waits", async () => {
	const { el, modal, saved } = open();
	await settled();
	slide(el, "ev", 1);
	hold.save = true;
	const saving = click(el.querySelector('[data-save="new"]'));
	await settled(10);
	assert.equal(el.querySelector("[data-cancel]").disabled, true, "Cancel is off while the save is on its way");
	modal.close();
	assert.equal(el.isConnected, true, "Escape does not close it either");
	assert.equal(el.querySelector(".pe-confirm").hidden, true, "and asks nothing: the edit is being kept");
	hold.save = false;
	heldSave();
	await saving;
	await settled(10);
	assert.equal(el.isConnected, false, "once saved it closes");
	assert.equal(saved.length, 1);
});

test("the shapes of the crop are one radio group: one stop of the keyboard, the arrows move the choice", async () => {
	const { el, modal } = open();
	await settled(20);
	const radios = el.querySelectorAll("[data-aspect]");
	const stops = () => radios.filter((radio) => radio.getAttribute("tabindex") === "0").map((radio) => radio.dataset.aspect);
	assert.deepEqual(stops(), ["free"], "only the shape chosen is a stop");
	assert.equal(radios.filter((radio) => radio.getAttribute("tabindex") === "-1").length, radios.length - 1);
	assert.equal(el.querySelector(".pe-aspects").getAttribute("role"), "radiogroup");
	assert.equal(press(radios[0], "ArrowRight").defaultPrevented, true);
	assert.equal(el.querySelector('[data-aspect="original"]').getAttribute("aria-checked"), "true", "an arrow chooses the next shape");
	assert.equal(document.activeElement, el.querySelector('[data-aspect="original"]'), "and takes the focus to it");
	assert.deepEqual(stops(), ["original"]);
	press(radios[1], "End");
	assert.deepEqual(stops(), ["4:5"]);
	press(radios.at(-1), "ArrowRight");
	assert.deepEqual(stops(), ["free"], "past the last it goes round to the first");
	press(radios[0], "ArrowLeft");
	assert.deepEqual(stops(), ["4:5"]);
	assert.equal(press(radios[0], "x").defaultPrevented, false, "another key is not the group's");
	modal.close();
	await click(el.querySelector("[data-discard]"));
});

test("a version edited again is previewed and saved on its own frame", async () => {
	requests.length = 0;
	const version = { id: "derivative_old", recipe: { ops: [{ op: "exposure", ev: 1 }] } };
	const { el } = open({ version });
	await settled();
	const preview = requests.find((call) => call.url.endsWith("/edit-preview"));
	assert.equal(preview.body.from, "derivative_old", "the preview is drawn on the version's frame");
	slide(el, "ev", 2);
	await click(el.querySelector('[data-save="new"]'));
	await settled(30);
	const create = requests.find((call) => String(call.url).endsWith("/intent/derivatives.create"));
	assert.equal(create.body.payload.from, "derivative_old", "a new version of it is made on that frame too");
	assert.equal(create.body.payload.replaces, undefined, "and replaces nothing");
});

test("a recipe that keeps its whole turned frame is kept that way when it is edited again", async () => {
	requests.length = 0;
	const version = { id: "derivative_wide", recipe: { ops: [{ op: "rotate", quarterTurns: 0, degrees: 5, inscribed: false }] } };
	const { el } = open({ version });
	await settled();
	assert.deepEqual(requests.find((call) => call.url.endsWith("/edit-preview")).body.recipe.ops, [{ op: "rotate", quarterTurns: 0, degrees: 5, inscribed: false }]);
	slide(el, "ev", 1);
	await click(el.querySelector('[data-save="replace"]'));
	await settled(30);
	const create = requests.find((call) => String(call.url).endsWith("/intent/derivatives.create"));
	assert.deepEqual(create.body.payload.recipe.ops[0], { op: "rotate", quarterTurns: 0, degrees: 5, inscribed: false });
});

test("when the drive disconnects during editing, preview and save show calm plain-language offline notices", async (t) => {
	const prevFetch = globalThis.fetch;
	t.after(() => { globalThis.fetch = prevFetch; });

	globalThis.fetch = async () => ({
		ok: false,
		status: 404,
		headers: new Map([["content-type", "application/json"]]),
		json: async () => ({ error: { code: "source_folder_not_connected", message: "The folder of this photo is not connected." } }),
	});
	const { el, modal } = open();
	await settled();
	assert.equal(el.querySelector(".pe-wait").textContent, "Drive not connected");
	assert.equal(el.querySelector(".pe-note").textContent, "Connect the drive holding this photo to edit it.");
	modal.close();

	// Preview succeeds, then drive disconnects before Save.
	globalThis.fetch = async (url) => {
		if (String(url).endsWith("/edit-preview")) {
			return { ok: true, status: 200, headers: new Map([["content-type", "image/jpeg"]]), arrayBuffer: async () => new ArrayBuffer(4) };
		}
		return {
			ok: false,
			status: 422,
			headers: new Map([["content-type", "application/json"]]),
			json: async () => ({ error: { code: "source_folder_not_connected", message: "The folder of this photo is not connected." } }),
		};
	};
	const second = open();
	await settled();
	slide(second.el, "ev", 1);
	await click(second.el.querySelector('[data-save="new"]'));
	await settled(30);
	assert.equal(second.el.querySelector(".pe-note").textContent, "Connect the drive holding this photo to save your edits.");
	second.modal.close();
	await click(second.el.querySelector("[data-discard]"));
});
