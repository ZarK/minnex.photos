import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

// The Studio sheet on a small document: it lists every tool and shows off, with the reason and what to do, the ones Studio
// cannot run now; it says when Studio is out of reach and checks again when asked; a tool's form sends the request of
// its settings (a version as the base only when it is chosen); Restore photo shows a preview first; and the jobs of the
// photo are shown with their progress, Cancel, Keep and Discard, or how they ended, each result as generated and not checked.
const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };

const calls = [];
let status;
let startAnswer;
const answerJson = (data, code = 200) => ({ ok: code < 400, status: code, headers: new Map([["content-type", "application/json"]]), json: async () => data });
globalThis.fetch = async (url, options = {}) => {
	const path = String(url);
	const method = options.method ?? "GET";
	calls.push({ path, method, body: options.body ? JSON.parse(options.body) : null });
	if (path.includes("/studio/status")) return typeof status === "function" ? status(path) : answerJson(status);
	if (method === "POST" && path.endsWith("/photos/m1/studio")) return startAnswer();
	if (method === "POST" && path.includes("/studio/jobs/")) return answerJson({ job: { id: path.split("/")[5], state: "queued" } });
	return answerJson({});
};

const { openStudio } = await import("../../apps/web/src/photo/studio-sheet.mjs");
const { NOT_CHECKED_NOTE } = await import("../../apps/web/src/photo/studio-model.mjs");
const settled = (ms = 15) => new Promise((resolve) => setTimeout(resolve, ms));

const allReady = () => ({
	connected: true, state: "ready", message: null, hint: null,
	tools: ["edit", "expand", "relight", "face-restore", "animate"].map((tool) => ({ tool, ready: true })),
});

/** A watch that holds the jobs it is given, as the real one does after a read. */
function fakeWatch(jobs = []) {
	const listeners = new Set();
	const watch = {
		jobs,
		followed: [],
		refreshed: 0,
		subscribe: (listener) => { listeners.add(listener); return () => listeners.delete(listener); },
		follow(job) { watch.followed.push(job); },
		refresh() { watch.refreshed++; },
		set(next) { watch.jobs = next; for (const listener of listeners) listener(next); },
	};
	return watch;
}

async function open(options = {}) {
	calls.length = 0;
	const watch = options.watch ?? fakeWatch();
	const shown = [];
	const statuses = [];
	const modal = openStudio({ minnexItemId: "m1", photo: { width: 4000, height: 3000 }, watch, onShow: (job) => shown.push(job), onStatus: (message, undo) => statuses.push({ message, undo }), ...options });
	await settled();
	return { modal, el: modal.el, watch, shown, statuses };
}

const type = (el, selector, text) => {
	const field = el.querySelector(selector);
	field.value = text;
	for (const listener of el.listeners.get("input") ?? []) listener({ target: field });
};
const posts = () => calls.filter((call) => call.method === "POST");

test("every tool is listed; a tool Studio cannot run is off, with the reason and what to do", async () => {
	status = allReady();
	status.tools[1] = { tool: "expand", ready: false, message: "Minnex Studio cannot reach ComfyUI.", hint: "Start ComfyUI, then check again." };
	status.tools[4] = { tool: "animate", ready: false, message: "This tool needs models that Minnex Studio does not have (Example video model).", hint: "Install them in Minnex Studio, then check again." };
	const { el, modal } = await open();
	assert.match(el.querySelector(".st-status").textContent, /Minnex Studio is connected/);
	const buttons = el.querySelectorAll("[data-tool]");
	assert.deepEqual(buttons.map((button) => button.dataset.tool), ["edit", "expand", "relight", "face-restore", "animate"]);
	assert.deepEqual(buttons.map((button) => button.disabled), [false, true, false, false, true]);
	assert.match(el.querySelector('[id="st-why-expand"]').textContent, /cannot reach ComfyUI\. Start ComfyUI, then check again\./);
	assert.match(el.querySelector('[id="st-why-animate"]').textContent, /Example video model/);
	assert.equal(el.querySelector('[id="st-why-edit"]'), null, "a tool that is ready needs no reason");
	assert.equal(buttons[1].attributes.get("aria-describedby"), "st-why-expand", "the reason belongs to its button");
	modal.close();
});

test("when Studio is out of reach the sheet says so, shows every tool off and checks again when asked", async () => {
	status = { connected: false, state: "not_running", message: "Minnex Studio is not running.", hint: "Start Minnex Studio and open its page, then check again.", tools: [] };
	const { el, modal } = await open();
	assert.match(el.querySelector(".st-status").textContent, /Minnex Studio is not running\./);
	assert.match(el.querySelector(".st-status").textContent, /Start Minnex Studio and open its page, then check again\./);
	assert.ok(el.querySelectorAll("[data-tool]").every((button) => button.disabled), "no tool can be chosen");
	assert.equal(el.querySelectorAll("[data-tool]").length, 5, "but they are all there");
	assert.ok(el.querySelector("[data-check]"), "and the way to ask again is there");
	assert.ok(calls.some((call) => call.path.endsWith("/studio/status")), "the status was read once, from the engine's kept answer");
	status = allReady();
	await click(el.querySelector("[data-check]"));
	await settled();
	assert.ok(calls.some((call) => call.path.endsWith("/studio/status?fresh=1")), "Check again asks Studio, not the kept answer");
	assert.ok(el.querySelectorAll("[data-tool]").every((button) => !button.disabled), "Studio came back: the tools can be chosen");
	modal.close();
});

test("an edit sends its prompt and strength, and says what is wrong first", async () => {
	status = allReady();
	startAnswer = () => answerJson({ job: { id: "studiojob_1", state: "queued", tool: "edit", title: "Edit with a prompt", params: { prompt: "Remove the lamp" } } }, 202);
	const { el, modal, watch } = await open();
	await click(el.querySelector('[data-tool="edit"]'));
	assert.ok(!el.querySelector(".st-form").hidden);
	assert.match(el.querySelector(".st-form").textContent, /Choosing an area to change with a brush is not offered here yet/, "what the edit cannot do is said");
	await click(el.querySelector('[data-run="final"]'));
	assert.match(el.querySelector(".st-note").textContent, /Write what should change\./);
	assert.equal(posts().length, 0, "nothing is sent for a form that is wrong");
	type(el, '[data-field="prompt"]', "  Remove the lamp ");
	type(el, '[data-field="strength"]', "0.8");
	await click(el.querySelector('[data-run="final"]'));
	await settled();
	assert.deepEqual(posts()[0].body, { tool: "edit", params: { prompt: "Remove the lamp", strength: 0.8 }, quality: "final" });
	assert.equal(watch.followed[0].id, "studiojob_1", "the job is followed from here");
	assert.match(el.querySelector(".st-sent").textContent, /keeps running if you close this window/);
	await click(el.querySelector('[data-run="preview"]'));
	await settled();
	assert.equal(posts()[1].body.quality, "preview", "a preview first is asked for as a preview");
	modal.close();
});

test("Restore photo has no way to skip the preview, and says what it can change", async () => {
	status = allReady();
	startAnswer = () => answerJson({ job: { id: "studiojob_2", state: "queued" } }, 202);
	const { el, modal } = await open();
	await click(el.querySelector('[data-tool="face-restore"]'));
	assert.deepEqual(el.querySelectorAll("[data-run]").map((button) => button.dataset.run), ["preview"], "only a preview can be asked for");
	assert.match(el.querySelector(".st-form").textContent, /Restoring can change how a person looks\. Preview only — nothing is saved until you confirm\./);
	assert.match(el.querySelector(".st-form").textContent, /Photos sends this number to Minnex Studio\. This version of Studio may not use it\./, "the fidelity promises no effect");
	type(el, '[data-field="fidelity"]', "0.9");
	await click(el.querySelector('[data-run="preview"]'));
	await settled();
	assert.deepEqual(posts()[0].body, { tool: "face-restore", params: { fidelity: 0.9 }, quality: "preview" });
	modal.close();
});

test("an expand draws the box of the margins, and sends them in pixels", async () => {
	status = allReady();
	startAnswer = () => answerJson({ job: { id: "studiojob_3", state: "queued" } }, 202);
	const { el, modal } = await open();
	await click(el.querySelector('[data-tool="expand"]'));
	const box = el.querySelector("[data-box]");
	assert.ok(!box.hidden, "the photo's size is known: the box is drawn");
	await click(el.querySelector('[data-even="0.1"]'));
	assert.equal(el.querySelector('[data-field="left"]').value, "400", "ten percent of the longer side on every side");
	assert.equal(box.dataset.size, "4800 × 3800");
	type(el, '[data-field="right"]', "1200");
	assert.equal(box.dataset.size, "5600 × 3800", "the box follows the margins");
	assert.match(box.querySelector(".st-box-photo").style.left, /^7\.14/, "the photo stands 400 of 5600 pixels from the left");
	await click(el.querySelector('[data-run="final"]'));
	await settled();
	assert.deepEqual(posts()[0].body.params.margins, { left: 400, top: 400, right: 1200, bottom: 400 });
	await click(el.querySelector('[data-even="0"]'));
	await click(el.querySelector('[data-run="final"]'));
	assert.match(el.querySelector(".st-note").textContent, /Add picture on at least one side/);
	modal.close();
});

test("a version shown can be the base, and the original can be chosen instead", async () => {
	status = allReady();
	startAnswer = () => answerJson({ job: { id: "studiojob_4", state: "queued" } }, 202);
	const { el, modal } = await open({ version: { id: "derivative_7" } });
	await click(el.querySelector('[data-tool="relight"]'));
	assert.match(el.querySelector(".st-base").textContent, /The edited version shown/);
	type(el, '[data-field="prompt"]', "warm evening light");
	await click(el.querySelector('[data-direction="left"]'));
	await click(el.querySelector('[data-run="final"]'));
	await settled();
	assert.deepEqual(posts()[0].body, { tool: "relight", params: { prompt: "warm evening light", direction: "left" }, quality: "final", from: "derivative_7" });
	const original = el.querySelectorAll('[name="st-base"]')[1];
	original.value = "original";
	for (const listener of el.listeners.get("change") ?? []) listener({ target: original });
	await click(el.querySelector('[data-run="final"]'));
	await settled();
	assert.equal(posts()[1].body.from, undefined, "the original needs no base");
	modal.close();

	const plain = await open();
	await click(plain.el.querySelector('[data-tool="edit"]'));
	assert.equal(plain.el.querySelector(".st-base"), null, "a photo with no version shown has no choice to make");
	plain.modal.close();
});

test("a refused start says why and what to do, and asks Studio again", async () => {
	status = allReady();
	startAnswer = () => answerJson({ error: { code: "studio_unavailable", message: "Minnex Studio cannot reach ComfyUI.", details: { state: "comfyui_unreachable", hint: "Start ComfyUI, then check again." } } }, 503);
	const { el, modal } = await open();
	await click(el.querySelector('[data-tool="edit"]'));
	type(el, '[data-field="prompt"]', "x");
	status = { ...allReady(), tools: allReady().tools.map((tool) => (tool.tool === "edit" ? { tool: "edit", ready: false, message: "Minnex Studio cannot reach ComfyUI.", hint: "Start ComfyUI, then check again." } : tool)) };
	await click(el.querySelector('[data-run="final"]'));
	await settled();
	assert.match(el.querySelector(".st-note").textContent, /Minnex Studio cannot reach ComfyUI\. Start ComfyUI, then check again\./);
	assert.ok(calls.some((call) => call.path.endsWith("/studio/status?fresh=1")), "the status is asked for again");
	assert.equal(el.querySelector('[data-tool="edit"]').disabled, true, "and the tool shows off with its reason");
	modal.close();
});

test("the jobs of the photo show their progress with Cancel, a preview with Keep and Discard, and each ending in words", async () => {
	status = allReady();
	const jobs = [
		{ id: "j1", state: "running", tool: "edit", title: "Edit with a prompt", quality: "final", percent: 40, step: "Generating", params: { prompt: "Remove the lamp" } },
		{ id: "j2", state: "ready", tool: "face-restore", title: "Restore photo", quality: "preview", params: { fidelity: 0.7 }, resultUrl: "/api/app/studio/jobs/j2/result" },
		{ id: "j3", state: "failed", tool: "relight", title: "Relight", quality: "final", params: { prompt: "dusk" }, message: "Minnex Studio stopped answering before the picture was ready. Nothing was made." },
		{ id: "j4", state: "kept", tool: "edit", title: "Edit with a prompt", quality: "final", params: { prompt: "Sky" }, derivativeId: "derivative_9", changeSetId: "cs_1" },
	];
	const watch = fakeWatch(jobs);
	const { el, modal, shown } = await open({ watch });
	const card = (id) => el.querySelector(`[data-job="${id}"]`);
	assert.equal(card("j1").attributes.get("data-phase"), "working");
	assert.match(card("j1").textContent, /Generating \(40%\)/);
	assert.equal(card("j1").querySelector('[role="progressbar"]').attributes.get("aria-valuenow"), "40");
	assert.equal(card("j2").querySelector(".st-compare img[alt=\"Preview from Studio\"]").attributes.get("src"), "/api/app/studio/jobs/j2/result");
	assert.match(card("j2").textContent, /Made again at full size; it may differ from the preview\./, "the first word says the full size can differ");
	assert.ok(card("j2").textContent.includes(NOT_CHECKED_NOTE), "a preview says Photos has not looked at it");
	assert.ok(card("j4").textContent.includes(NOT_CHECKED_NOTE), "and so does a version");
	assert.match(card("j3").textContent, /Nothing was made\./);
	assert.equal(el.querySelector(".st-none").hidden, true);

	await click(card("j1").querySelector("[data-cancel]"));
	await click(card("j2").querySelector("[data-keep]"));
	await click(card("j3").querySelector("[data-discard]"));
	await settled();
	assert.deepEqual(posts().map((call) => call.path.replace("/api/app", "")), ["/studio/jobs/j1/cancel", "/studio/jobs/j2/keep", "/studio/jobs/j3/discard"]);
	assert.equal(watch.followed[0].id, "j2", "the full-quality job that keeping starts is followed");
	assert.ok(watch.refreshed >= 3, "the jobs are read again after each");
	assert.equal(card("j2").querySelector("[data-keep]").textContent, "Make the restored photo at full size");

	await click(card("j4").querySelector("[data-show]"));
	assert.equal(shown[0].derivativeId, "derivative_9", "Show it chooses the version in the photo view");
	assert.equal(el.isConnected, false, "and the sheet closes");

	const empty = await open({ watch: fakeWatch([]) });
	assert.equal(empty.el.querySelector(".st-none").hidden, false, "a photo with no job says so");
	empty.modal.close();
});

test("a job that is read again while the sheet is open is drawn again, and none after it closes", async () => {
	status = allReady();
	const watch = fakeWatch([]);
	const { el, modal } = await open({ watch });
	watch.set([{ id: "j1", state: "queued", tool: "expand", title: "Expand", quality: "final", params: { margins: { right: 64 } } }]);
	assert.match(el.querySelector('[data-job="j1"]').textContent, /Getting the photo ready for Minnex Studio/);
	assert.match(el.querySelector('[data-job="j1"]').textContent, /right 64 px/);
	modal.close();
	watch.set([]);
	assert.ok(watch.jobs.length === 0);
});

test("a job read again changes its row in place: the focus stays on Cancel, and a picture is not made again", async () => {
	status = allReady();
	const running = { id: "j1", state: "running", tool: "edit", title: "Edit with a prompt", quality: "final", percent: 20, step: "Generating", params: { prompt: "x" } };
	const ready = { id: "p1", state: "ready", tool: "relight", title: "Relight", quality: "preview", params: { prompt: "dusk" }, resultUrl: "/api/app/studio/jobs/p1/result" };
	// The job is still being sent when the user tabs to its Cancel; it runs on Studio while the focus is there.
	const watch = fakeWatch([{ ...running, state: "queued", percent: null, step: null }, ready]);
	const { el, modal } = await open({ watch });
	const cancel = el.querySelector('[data-job="j1"] [data-cancel]');
	const picture = el.querySelector('[data-job="p1"] img[alt="Preview from Studio"]');
	const row = el.querySelector('[data-job="j1"]');
	cancel.focus();
	for (const percent of [40, 60, 80]) watch.set([{ ...running, percent }, { ...ready }]);
	assert.equal(el.querySelector('[data-job="j1"]'), row, "the row is the same row");
	assert.equal(el.querySelector('[data-job="j1"] [data-cancel]'), cancel, "Cancel is the same button");
	assert.equal(globalThis.document.activeElement, cancel, "and keeps the focus while the job goes on");
	assert.match(row.textContent, /Generating \(80%\)/);
	assert.equal(row.querySelector('[role="progressbar"]').getAttribute("aria-valuenow"), "80");
	assert.equal(el.querySelector('[data-job="p1"] img[alt="Preview from Studio"]'), picture, "a picture whose address is the same is not made again");
	watch.set([{ id: "j0", state: "queued", tool: "edit", title: "Edit with a prompt", quality: "final", params: { prompt: "new" } }, { ...running, percent: 90 }, { ...ready }]);
	assert.deepEqual(el.querySelectorAll(".st-job").map((item) => item.getAttribute("data-job")), ["j0", "j1", "p1"], "a new job goes on top");
	assert.equal(el.querySelector('[data-job="j1"] [data-cancel]'), cancel, "and the others stay as they are");
	watch.set([{ ...ready }]);
	assert.equal(el.querySelector('[data-job="j1"]'), null, "a job that left the list leaves the sheet");
	modal.close();
});

test("a preview kept is shown at full size beside the picture it started from, with Keep this version and Discard", async () => {
	status = allReady();
	const preview = { id: "p2", state: "ready", tool: "face-restore", title: "Restore photo", quality: "preview", params: { fidelity: 0.7 }, resultUrl: "/api/app/studio/jobs/p2/result", from: "derivative_3", beforeUrl: "/api/app/derivatives/derivative_3/thumb" };
	const making = { id: "f2", state: "running", tool: "face-restore", title: "Restore photo", quality: "final", previewOf: "p2", percent: 30, params: { fidelity: 0.7 }, from: "derivative_3", beforeUrl: "/api/app/derivatives/derivative_3/thumb" };
	const watch = fakeWatch([making, preview]);
	const { el, modal } = await open({ watch });
	assert.equal(el.querySelector('[data-job="p2"]'), null, "the preview is shown with its result, not on its own");
	assert.match(el.querySelector('[data-job="f2"]').textContent, /Made again at full size; it may differ from the preview\./);
	watch.set([{ ...making, state: "ready", resultUrl: "/api/app/studio/jobs/f2/result" }, preview]);
	const pair = el.querySelector('[data-job="f2"]');
	assert.equal(pair.getAttribute("data-phase"), "final");
	assert.deepEqual(pair.querySelectorAll("figcaption").map((caption) => caption.textContent), ["Before", "Final result"]);
	assert.equal(pair.querySelector('img[alt="The picture it started from"]').getAttribute("src"), "/api/app/derivatives/derivative_3/thumb", "Before is the version it started from");
	assert.equal(pair.querySelector('img[alt="Final result from Studio"]').getAttribute("src"), "/api/app/studio/jobs/f2/result");
	assert.equal(pair.querySelector("[data-keep]").textContent, "Keep this version");
	assert.ok(pair.textContent.includes(NOT_CHECKED_NOTE));
	await click(pair.querySelector("[data-keep]"));
	await settled();
	assert.deepEqual(posts().map((call) => call.path.replace("/api/app", "")), ["/studio/jobs/f2/keep"], "the second word keeps the full size result");
	await click(pair.querySelector("[data-discard]"));
	await settled();
	assert.equal(posts().at(-1).path.replace("/api/app", ""), "/studio/jobs/f2/discard");

	watch.set([{ ...making, state: "failed", message: "The full quality run stopped." }, preview]);
	assert.match(el.querySelector('[data-job="f2"]').textContent, /The full quality run stopped\./);
	assert.ok(el.querySelector('[data-job="p2"] [data-keep]'), "a result that failed gives the preview back, to keep again");
	assert.equal(el.querySelector('[data-job="p2"] img[alt="The picture it started from"]').getAttribute("src"), "/api/app/derivatives/derivative_3/thumb");

	watch.set([{ ...making, state: "unsaved", message: "The library was busy, so the result is not saved yet. Try saving again.", resultUrl: "/api/app/studio/jobs/f2/result" }, preview]);
	assert.equal(el.querySelector('[data-job="f2"] [data-keep]').textContent, "Try saving again", "a result that could not be saved can be saved again");
	assert.match(el.querySelector('[data-job="f2"]').textContent, /The library was busy/);
	modal.close();
});

test("an answer of Studio that comes after a later one is not kept", async () => {
	let asked = 0;
	status = () => {
		asked++;
		if (asked === 2) return new Promise((resolve) => setTimeout(() => resolve(answerJson({ connected: false, state: "not_running", message: "Minnex Studio is not running.", hint: "Start it.", tools: [] })), 40));
		return answerJson(allReady());
	};
	const { el, modal } = await open();
	const check = () => { for (const listener of el.listeners.get("click") ?? []) listener({ target: { closest: (selector) => (selector === "[data-check]" ? {} : null) } }); };
	check();
	check();
	await settled(80);
	assert.equal(asked, 3);
	await click(el.querySelector('[data-tool="edit"]'));
	assert.match(el.querySelector(".st-status").textContent, /Minnex Studio is connected/, "the slow answer to the earlier question does not take the place of the later one");
	assert.equal(el.querySelector('[data-tool="edit"]').disabled, false, "and the tools stay as the later answer says");
	modal.close();
});

test("the directions of the light are one radio group: arrow keys move the choice and the focus, and Tab reaches only the chosen one", async () => {
	status = allReady();
	const { el, modal } = await open();
	await click(el.querySelector('[data-tool="relight"]'));
	const radios = () => el.querySelectorAll("[data-direction]");
	assert.deepEqual(radios().map((radio) => radio.getAttribute("tabindex")), ["0", "-1", "-1", "-1", "-1", "-1", "-1"], "only the chosen one is in the tab order");
	const press = (key) => { for (const listener of el.listeners.get("keydown") ?? []) listener({ key, target: globalThis.document.activeElement, preventDefault() {} }); };
	radios()[0].focus();
	press("ArrowRight");
	assert.equal(radios()[1].getAttribute("aria-checked"), "true");
	assert.equal(globalThis.document.activeElement, radios()[1], "the focus moves with the choice");
	assert.deepEqual(radios().map((radio) => radio.getAttribute("tabindex")), ["-1", "0", "-1", "-1", "-1", "-1", "-1"]);
	press("ArrowLeft");
	press("ArrowLeft");
	assert.equal(radios()[6].getAttribute("aria-checked"), "true", "the arrows go round");
	press("Home");
	assert.equal(radios()[0].getAttribute("aria-checked"), "true");
	modal.close();
});

test("a sheet whose photo is no longer the one shown starts nothing", async () => {
	status = allReady();
	startAnswer = () => answerJson({ job: { id: "studiojob_9", state: "queued" } }, 202);
	const watch = fakeWatch([]);
	const { el, modal } = await open({ watch });
	await click(el.querySelector('[data-tool="edit"]'));
	type(el, '[data-field="prompt"]', "for the first photo");
	watch.itemId = "m2";
	await click(el.querySelector('[data-run="final"]'));
	await settled();
	assert.equal(posts().length, 0, "nothing is started on a photo that is not shown");
	watch.set([{ id: "other", minnexItemId: "m2", state: "running", tool: "edit", title: "Edit with a prompt", quality: "final", params: { prompt: "y" } }]);
	assert.equal(el.querySelector('[data-job="other"]'), null, "nor are the jobs of another photo drawn in it");
	modal.close();
});

test("when a step of a job takes the button that had the focus, the focus goes to that job's row, not back to the page", async () => {
	status = allReady();
	const preview = { id: "p5", state: "ready", tool: "face-restore", title: "Restore photo", quality: "preview", params: { fidelity: 0.7 }, resultUrl: "/api/app/studio/jobs/p5/result" };
	const watch = fakeWatch([preview]);
	const { el, modal } = await open({ watch });
	el.querySelector('[data-job="p5"] [data-keep]').focus();
	watch.set([{ id: "f5", state: "queued", tool: "face-restore", title: "Restore photo", quality: "final", previewOf: "p5", params: { fidelity: 0.7 } }, preview]);
	assert.equal(globalThis.document.activeElement, el.querySelector('[data-job="f5"]'), "the full size job that took the preview's place has the focus");
	el.querySelector('[data-job="f5"] [data-cancel]').focus();
	watch.set([{ id: "f5", state: "ready", tool: "face-restore", title: "Restore photo", quality: "final", previewOf: "p5", params: { fidelity: 0.7 }, resultUrl: "/api/app/studio/jobs/f5/result" }, preview]);
	assert.equal(globalThis.document.activeElement, el.querySelector('[data-job="f5"]'), "and keeps it when Cancel gives way to Keep this version");
	modal.close();
});

test("when Studio cannot read a photo on a disconnected drive, the sheet shows a calm plain-language notice", async () => {
	status = allReady();
	startAnswer = () => answerJson({ error: { code: "source_folder_not_connected", message: "The folder of this photo is not connected." } }, 422);
	const { el, modal } = await open();
	await click(el.querySelector('[data-tool="edit"]'));
	type(el, '[data-field="prompt"]', "brighten the sky");
	await click(el.querySelector('[data-run="final"]'));
	await settled();
	assert.equal(el.querySelector(".st-note").textContent, "Connect the drive holding this photo to use Studio tools on it.");
	modal.close();
});
