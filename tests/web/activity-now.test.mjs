import assert from "node:assert/strict";
import test from "node:test";

// The Activity page mounted on a small stand-in for the document: enough markup, selectors and events to follow the
// lines of Now and the Details of a work across the page's reads.

const VOID = new Set(["img", "br", "input"]);
const ENTITIES = { amp: "&", lt: "<", gt: ">", quot: '"', "#39": "'" };
const decode = (text) => text.replace(/&(amp|lt|gt|quot|#39);/g, (_, name) => ENTITIES[name]);
const camel = (name) => name.replace(/-([a-z])/g, (_, letter) => letter.toUpperCase());
const kebab = (name) => name.replace(/[A-Z]/g, (letter) => `-${letter.toLowerCase()}`);

class FakeElement {
	constructor(tag) {
		this.tagName = tag.toUpperCase();
		this.parentElement = null;
		this.childNodes = [];
		this.attrs = new Map();
		this.style = {};
		this.listeners = new Map();
		this.root = false;
		const el = this;
		this.dataset = new Proxy({}, {
			get: (_, key) => (typeof key === "string" ? el.attrs.get(`data-${kebab(key)}`) : undefined),
			set: (_, key, value) => (el.attrs.set(`data-${kebab(key)}`, String(value)), true),
			ownKeys: () => [...el.attrs.keys()].filter((name) => name.startsWith("data-")).map((name) => camel(name.slice(5))),
			getOwnPropertyDescriptor: (_, key) => (el.attrs.has(`data-${kebab(key)}`) ? { enumerable: true, configurable: true, value: el.attrs.get(`data-${kebab(key)}`) } : undefined),
		});
		this.classList = {
			contains: (name) => el.className.split(/\s+/).includes(name),
			add: (name) => { if (!el.classList.contains(name)) el.className = `${el.className} ${name}`.trim(); },
			remove: (name) => { el.className = el.className.split(/\s+/).filter((each) => each && each !== name).join(" "); },
			toggle: (name, on = !el.classList.contains(name)) => (on ? el.classList.add(name) : el.classList.remove(name)),
		};
	}

	get children() { return this.childNodes.filter((node) => node instanceof FakeElement); }
	get firstChild() { return this.childNodes[0] ?? null; }
	get firstElementChild() { return this.children[0] ?? null; }
	get nextSibling() { return this.parentElement?.childNodes[this.parentElement.childNodes.indexOf(this) + 1] ?? null; }
	get previousElementSibling() { const siblings = this.parentElement?.children ?? []; return siblings[siblings.indexOf(this) - 1] ?? null; }
	get isConnected() { let el = this; while (el.parentElement) el = el.parentElement; return el.root; }
	get offsetParent() { return this.parentElement; }
	get attributes() { return [...this.attrs].map(([name, value]) => ({ name, value })); }
	getAttribute(name) { return this.attrs.get(name) ?? null; }
	setAttribute(name, value) { this.attrs.set(name, String(value)); }
	hasAttribute(name) { return this.attrs.has(name); }
	removeAttribute(name) { this.attrs.delete(name); }
	get className() { return this.attrs.get("class") ?? ""; }
	set className(value) { this.attrs.set("class", value); }
	get hidden() { return this.attrs.has("hidden"); }
	set hidden(value) { if (value) this.attrs.set("hidden", ""); else this.attrs.delete("hidden"); }
	get disabled() { return this.attrs.has("disabled"); }
	set disabled(value) { if (value) this.attrs.set("disabled", ""); else this.attrs.delete("disabled"); }
	get textContent() { return this.childNodes.map((node) => (node instanceof FakeElement ? node.textContent : node.text)).join(""); }
	set textContent(value) { this.replaceChildren(); this.childNodes.push({ text: String(value) }); }
	set innerHTML(html) {
		this.replaceChildren();
		const open = [this];
		for (const [, closing, tag, attrs, text] of String(html).matchAll(/<\/([a-z0-9]+)\s*>|<([a-z0-9]+)((?:\s+[^\s=>"']+(?:="[^"]*")?)*)\s*\/?>|([^<]+)/gi)) {
			if (closing) open.pop();
			else if (tag) {
				const el = new FakeElement(tag);
				for (const [, name, value = ""] of attrs.matchAll(/([^\s=]+)(?:="([^"]*)")?/g)) el.attrs.set(name, decode(value));
				open.at(-1).append(el);
				if (!VOID.has(tag.toLowerCase())) open.push(el);
			} else open.at(-1).childNodes.push({ text: decode(text) });
		}
	}

	append(...nodes) { for (const node of nodes) this.insertBefore(node, null); }
	/** Moving an element in the document takes it out first, as a browser's insertBefore does, so it loses the focus. */
	insertBefore(node, before) {
		node.remove?.();
		node.parentElement = this;
		const at = before ? this.childNodes.indexOf(before) : -1;
		this.childNodes.splice(at < 0 ? this.childNodes.length : at, 0, node);
		return node;
	}
	remove() {
		if (!this.parentElement) return;
		this.dropFocus();
		this.parentElement.childNodes.splice(this.parentElement.childNodes.indexOf(this), 1);
		this.parentElement = null;
	}
	replaceWith(node) { this.parentElement.insertBefore(node, this); this.remove(); }
	replaceChildren(...nodes) {
		for (const node of this.children) {
			node.dropFocus();
			node.parentElement = null;
		}
		this.childNodes = [];
		this.append(...nodes);
	}
	contains(node) { for (let el = node; el; el = el.parentElement) if (el === this) return true; return false; }
	/** As in a browser: the focus of an element taken out of the document, or inside one, goes to the body. */
	dropFocus() { if (this.isConnected && this.contains(document.activeElement)) document.activeElement = body; }

	addEventListener(type, listener) { this.listeners.set(type, [...(this.listeners.get(type) ?? []), listener]); }
	focus() { document.activeElement = this; }
	scrollIntoView() { this.scrolledTo = true; }
	closest(selector) { for (let el = this; el; el = el.parentElement) if (el.matches(selector)) return el; return null; }
	querySelector(selector) { return this.querySelectorAll(selector)[0] ?? null; }
	querySelectorAll(selector) {
		const found = [];
		const walk = (el) => { for (const child of el.children) { if (child.matches(selector, this)) found.push(child); walk(child); } };
		walk(this);
		return found;
	}

	/** Selectors of tags, classes, [attributes] and :scope, joined by descendant and child combinators, in comma lists. */
	matches(selector, scope = null) {
		return selector.split(",").some((one) => {
			// Compounds and the combinators between them, a space standing for a descendant.
			const words = one.trim().replace(/\s*>\s*/g, " > ").split(/\s+/);
			const parts = words.flatMap((word, index) => (index > 0 && word !== ">" && words[index - 1] !== ">" ? [" ", word] : [word]));
			let el = this;
			if (!el.matchesOne(parts.at(-1), scope)) return false;
			for (let index = parts.length - 2; index > 0; index -= 2) {
				const [combinator, compound] = [parts[index], parts[index - 1]];
				if (combinator === ">") {
					el = el.parentElement;
					if (!el?.matchesOne(compound, scope)) return false;
				} else {
					do el = el.parentElement; while (el && !el.matchesOne(compound, scope));
					if (!el) return false;
				}
			}
			return true;
		});
	}

	matchesOne(compound, scope) {
		if (compound === ":scope") return this === scope;
		const [, tag, rest] = /^([a-z0-9]*)(.*)$/i.exec(compound);
		if (tag && tag.toUpperCase() !== this.tagName) return false;
		return [...rest.matchAll(/\.([\w-]+)|\[([\w-]+)(?:~?="([^"]*)")?\]/g)].every(([, name, attribute, value]) =>
			(name ? this.classList.contains(name) : this.attrs.has(attribute) && (value === undefined || this.attrs.get(attribute) === value)));
	}
}

const body = new FakeElement("body");
body.root = true;
globalThis.document = { body, activeElement: null, hidden: false, createElement: (tag) => new FakeElement(tag), addEventListener() {} };
globalThis.HTMLElement = FakeElement;
globalThis.matchMedia = () => ({ matches: true });

const { mount } = await import("../../apps/web/src/activity/activity-page.mjs");
const { createExports } = await import("../../apps/web/src/engine/exports.mjs");

/** Lets the page's reads answer. */
async function settle() {
	for (let round = 0; round < 6; round++) await new Promise((resolve) => setImmediate(resolve));
}

/** A click on a button, going up from it as the browser's does. */
function click(button) {
	const event = { target: button, preventDefault() {}, stopPropagation() {} };
	for (let el = button; el; el = el.parentElement) for (const listener of el.listeners.get("click") ?? []) listener(event);
}

const named = { kind: "change", topic: "faces.assign", refs: { changeSetIds: ["c1"], personIds: ["p1"], origin: "user" }, counts: { changes: 1 } };
const copies = { kind: "library", topic: "copies", refs: { changeSetIds: ["c9"], origin: "engine" }, counts: { changes: 1 } };
const work = (workId, reasons, extra = {}) => ({ workId, state: "running", wholeLibrary: false, reasons, progress: { done: 4, total: 10 }, createdAt: "2026-10-03T12:00:00.000Z", startedAt: "2026-10-03T12:00:01.000Z", openJobIds: [`${workId}_job`], waiting: null, ...extra });
const job = (jobId, workId, state = "running") => ({ jobId, type: "enrichment", name: "Updating 10 photos after your change", state, counts: { totalItems: 10, completedItems: 4 }, work: { workId } });

/** The engine as the page reads it: answers by path, which a test changes between reads. */
function fakeEngine() {
	const answers = {
		"/jobs": { jobs: [job("work_a_job", "work_a"), job("e2", "work_b"), job("e3", "work_b")] },
		"/work": { work: [work("work_a", [named]), work("work_b", [copies], { openJobIds: ["e2", "e3"] })] },
		"/work/work_a": { work: { ...work("work_a", [named]), steps: [{ stageId: "find_trips", state: "running", done: 3, total: 21, failed: 0 }, { stageId: "summarize_days", state: "running", done: 0, total: 0, failed: 0 }], completedAt: null, photos: { count: 21, wholeLibrary: false } } },
		"/imports/recent": { imports: [] },
		"/exports": { exports: [] },
		"/people": { people: [] },
		"/intent/changes": { cursor: 1, changeSets: [{ changeSetId: "c1", cursor: 1, command: "faces.assign", label: "2 faces named Anna", origin: "user", revertsChangeSetId: null, minnexItemIds: ["m1", "m2"], personIds: ["p1"], createdAt: new Date().toISOString() }] },
	};
	const asked = [];
	const client = {
		async get(path) {
			asked.push(path);
			const [at, search] = path.split("?");
			// An answer that depends on the query is a function of it.
			const answer = typeof answers[at] === "function" ? answers[at](new URLSearchParams(search)) : answers[at];
			if (answer === undefined) throw Object.assign(new Error(`Nothing at ${path}`), { status: 404 });
			return structuredClone(answer);
		},
		async request(path, { method }) {
			asked.push(`${method} ${path}`);
			return null;
		},
		async post(path, body) {
			asked.push(`POST ${path} ${JSON.stringify(body)}`);
			return { jobId: "job_rerun" };
		},
	};
	return { answers, asked, engine: { client, exports: createExports(client), events: { on: () => () => {} }, personCards: { many: async () => [] }, items: { tiles: async () => [] } } };
}

/** The page mounted and read once; `setUp` changes what the engine answers before that. */
async function openPage(t, setUp = () => {}) {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const fake = fakeEngine();
	setUp(fake.answers);
	const host = new FakeElement("div");
	body.replaceChildren(host);
	const shown = [];
	const went = [];
	const said = [];
	const page = mount(host, { engine: fake.engine, from: { label: "Activity", path: "/activity" }, setAside() {}, status: (message) => said.push(message), go: (path) => went.push(path), openPhoto() {}, showPhotos: (spec) => shown.push(spec) });
	page.show({ params: new URLSearchParams() });
	await settle();
	const rows = () => [...host.querySelectorAll(".act-running > li")];
	return { ...fake, host, page, shown, went, said, rows, row: (key) => rows().find((el) => el.dataset.key === key) };
}

test("each background work is a line of its own that keeps its element, its bar and its focused button across reads", async (t) => {
	const { answers, rows, row } = await openPage(t);
	assert.deepEqual(rows().map((el) => [el.dataset.key, el.querySelector("b").textContent, el.querySelector(".act-run-text > .act-dim").textContent]), [
		["work:work_a", "Updating best photos, days and trips for the faces you named", "4 of 10 photos"],
		["work:work_b", "Updating grouped copies", "4 of 10 photos"],
	]);
	const line = row("work:work_a");
	const details = line.querySelector("[data-line]");
	details.focus();
	assert.equal(line.querySelector(".act-bar i").style.width, "40.0%");
	assert.equal(row("work:work_b").querySelector("[data-pause]")?.dataset.pause, "e2 e3", "multi-job work exposes Pause for all open jobs");

	answers["/work"].work = [work("work_a", [named], { state: "paused", progress: { done: 8, total: 10 } }), work("work_c", [{ kind: "rules", topic: "story_rules", rules: { name: "story_rules", version: 4 }, refs: {}, counts: {} }], { wholeLibrary: true })];
	answers["/jobs"].jobs = [job("work_a_job", "work_a", "paused"), job("e4", "work_c")];
	const pause = line.querySelector("[data-pause]");
	t.mock.timers.tick(10_000);
	await settle();
	assert.deepEqual(rows().map((el) => el.dataset.key), ["work:work_a", "work:work_c"], "the work that ended went, the new one came after");
	assert.equal(row("work:work_a"), line, "the line is the same element");
	assert.equal(line.querySelector("[data-line]"), details, "and so is its Details button");
	assert.equal(document.activeElement, details, "which keeps the focus");
	assert.equal(line.querySelector("[data-pause]"), pause, "Pause became Resume in place");
	assert.equal(pause.textContent, "Resume");
	assert.equal(line.querySelector(".act-bar i").style.width, "80.0%");
	assert.equal(line.querySelector(".act-paused").hidden, false);
	const whole = row("work:work_c");
	assert.equal(whole.querySelector("b").textContent, "Applying this version's new rules for trips");
	assert.equal(whole.querySelector(".act-run-text > .act-dim").textContent, "Working on the whole library");
	assert.ok(whole.querySelector(".act-bar").classList.contains("busy"), "a bar that shows it works, not how far");
	t.mock.timers.reset();
});

test("a line whose Pause comes and goes keeps its Details button, the focus on it, and the way back from its open sheet", async (t) => {
	const { answers, row } = await openPage(t, (answers) => {
		answers["/work"].work[1] = work("work_b", [copies], { state: "stopping", openJobIds: ["e2"] });
		answers["/work/work_b"] = { work: { ...work("work_b", [copies]), steps: [], completedAt: null, photos: { count: 10, wholeLibrary: false } } };
	});
	const line = row("work:work_b");
	const details = line.querySelector("[data-line]");
	const roles = () => [...line.querySelector(".act-run-acts").children].map((button) => Object.keys(button.dataset)[0]);
	assert.deepEqual(roles(), ["line"]);
	details.focus();

	// The work runs with an open job now, which Pause acts on.
	answers["/work"].work[1] = work("work_b", [copies], { state: "running", openJobIds: ["e2"] });
	answers["/jobs"].jobs = [job("work_a_job", "work_a"), job("e2", "work_b")];
	t.mock.timers.tick(10_000);
	await settle();
	assert.deepEqual(roles(), ["line", "pause"], "Pause came after Details");
	assert.equal(line.querySelector("[data-line]"), details, "Details is the same button");
	assert.equal(document.activeElement, details, "which keeps the focus");

	click(details);
	await settle();
	const sheet = body.querySelector(".app-modal.ad-sheet");
	assert.ok(sheet.isConnected);
	// The work begins stopping while its sheet is open: Pause goes again.
	answers["/work"].work[1] = work("work_b", [copies], { state: "stopping", openJobIds: ["e2"] });
	answers["/jobs"].jobs = [job("work_a_job", "work_a"), job("e2", "work_b", "cancelling")];
	t.mock.timers.tick(10_000);
	await settle();
	assert.deepEqual(roles(), ["line"], "Pause went");
	assert.equal(line.querySelector("[data-line]"), details, "Details stayed");
	assert.ok(sheet.isConnected, "the sheet stays open over the page's read");

	click(sheet.querySelector("[data-modal-close]"));
	assert.equal(document.activeElement, details, "closing the sheet gives the focus back to the Details it was opened from");
	t.mock.timers.reset();
});

test("the Details of the photos waiting for their weather read them at the page's own pace while the weather service rests", async (t) => {
	const summary = { jobState: "completed", phase: "done", sourceFolders: ["D:\\Family"], found: 8, previewed: 8, weather: { waiting: 5, done: 3 } };
	const { asked, row } = await openPage(t, (answers) => {
		answers["/work"].work = [];
		answers["/jobs"].jobs = [];
		answers["/imports/recent"] = { imports: [{ job: { jobId: "imp1", type: "import", name: "Family", state: "completed", createdAt: "2026-10-03T10:00:00.000Z" }, summary, own: null }] };
		answers["/jobs/imp1/tallies"] = summary;
		answers["/weather/status"] = { online: true, resting: true, restEndsAt: new Date(Date.now() + 3_600_000).toISOString(), restFor: "hour" };
	});
	const reads = () => asked.filter((path) => path === "/jobs/imp1/tallies").length;
	click(row("weather").querySelector("[data-line]"));
	await settle();
	const sheet = body.querySelector(".app-modal.ad-sheet");
	assert.equal(sheet.querySelector(".app-modal-title b").textContent, "Waiting for weather data (5 photos)");
	assert.equal(reads(), 1);
	t.mock.timers.tick(3000);
	await settle();
	assert.equal(reads(), 1, "not every few seconds: nothing moves while the service rests");
	t.mock.timers.tick(17_000);
	await settle();
	assert.equal(reads(), 2, "but as often as the page reads its line");
	click(sheet.querySelector("[data-modal-close]"));
	t.mock.timers.reset();
});

test("the Details of a work follow it every few seconds while open, survive the page's reads, and stop when closed", async (t) => {
	const { asked, host, row, shown } = await openPage(t);
	const details = row("work:work_a").querySelector("[data-line]");
	details.focus();
	click(details);
	await settle();
	const sheet = body.querySelector(".app-modal.ad-sheet");
	assert.ok(sheet, "a big centred sheet");
	assert.equal(sheet.querySelector(".app-modal-title b").textContent, "Updating best photos, days and trips for the faces you named");
	assert.deepEqual([...sheet.querySelectorAll(".ad-sec h3")].map((h) => h.textContent), ["Why", "Steps", "Photos", "Timing"]);
	assert.match(sheet.querySelector('[data-part="why"]').textContent, /^Triggered by: “Named 2 faces: Anna”\./);
	const [counted, uncounted] = sheet.querySelectorAll('[data-part="steps"] li');
	assert.equal(counted.querySelector(".ad-num").textContent, "3 of 21 photos — group travel days away from home");
	assert.equal(counted.querySelector(".ad-track i").getAttribute("style"), "width:14.3%");
	assert.equal(uncounted.querySelector(".ad-state").textContent, "Working");
	assert.ok(uncounted.querySelector(".ad-track").classList.contains("busy"), "a step that counts no photos shows that it works");
	assert.equal(uncounted.querySelector(".ad-track i").hasAttribute("style"), false, "with no width of its own over the moving bar's");
	const reads = () => asked.filter((path) => path === "/work/work_a").length;
	assert.equal(reads(), 1);
	const open = sheet.querySelector("[data-open-photos]");
	t.mock.timers.tick(3000);
	await settle();
	assert.equal(reads(), 2, "the sheet follows the work every 3 s");
	assert.equal(sheet.querySelector("[data-open-photos]"), open, "a part that did not change keeps its buttons");
	t.mock.timers.tick(7000);
	await settle();
	assert.ok(sheet.isConnected, "the page's own read leaves the sheet open");
	assert.equal(host.querySelector('[data-line="work:work_a"]'), details);

	click(sheet.querySelector("[data-modal-close]"));
	assert.equal(sheet.isConnected, false);
	assert.equal(document.activeElement, details, "the focus goes back to the Details button");
	const after = reads();
	t.mock.timers.tick(9000);
	await settle();
	assert.equal(reads(), after, "a closed sheet reads nothing more");

	click(details);
	await settle();
	click(body.querySelector(".app-modal [data-open-photos]"));
	assert.deepEqual(shown, [{ scope: { workId: "work_a" }, title: "Updating best photos, days and trips for the faces you named", from: { label: "Activity", path: "/activity" } }], "its photos open in the Library, with the way back to Activity");
	t.mock.timers.reset();
});

test("the Details of a work show the owner's change in What was done", async (t) => {
	const { host, row } = await openPage(t);
	const line = host.querySelector('[data-sets="c1"]');
	assert.ok(line, "the line of the change names its change set");
	click(row("work:work_a").querySelector("[data-line]"));
	await settle();
	click(body.querySelector(".app-modal [data-show-change]"));
	assert.equal(body.querySelector(".app-modal"), null, "the sheet closes");
	assert.ok(line.scrolledTo, "the line is scrolled to");
	assert.ok(line.classList.contains("act-flash"), "and lit up");
	t.mock.timers.tick(2000);
	assert.ok(!line.classList.contains("act-flash"), "for a moment");
	t.mock.timers.reset();
});

test("a line that ends leaves the lines after it where they are, so the focus on their Details stays", async (t) => {
	const { answers, rows, row } = await openPage(t);
	const details = row("work:work_b").querySelector("[data-line]");
	details.focus();
	// The first of the two lines ends.
	answers["/work"].work = [answers["/work"].work[1]];
	answers["/jobs"].jobs = [job("e2", "work_b"), job("e3", "work_b")];
	t.mock.timers.tick(10_000);
	await settle();
	assert.deepEqual(rows().map((el) => el.dataset.key), ["work:work_b"]);
	assert.equal(row("work:work_b").querySelector("[data-line]"), details);
	assert.equal(document.activeElement, details, "the line after the one that ended was not moved, so its Details keeps the focus");
	t.mock.timers.reset();
});

test("a Pause the engine refuses leaves its button free to try again, while the line goes on moving", async (t) => {
	const { answers, engine, row } = await openPage(t);
	engine.client.request = async () => {
		throw Object.assign(new Error("This work cannot be paused right now."), { status: 409 });
	};
	const pause = row("work:work_a").querySelector("[data-pause]");
	click(pause);
	assert.equal(pause.disabled, true, "not pressed twice while the engine is asked");
	await settle();
	assert.equal(pause.disabled, false, "free again once the engine said no");
	answers["/work"].work[0] = work("work_a", [named], { progress: { done: 9, total: 10 } });
	t.mock.timers.tick(10_000);
	await settle();
	assert.equal(row("work:work_a").querySelector(".act-bar i").style.width, "90.0%");
	assert.equal(row("work:work_a").querySelector("[data-pause]"), pause);
	assert.equal(pause.disabled, false);
	t.mock.timers.reset();
});

test("the Details of a work say the changes What was done does not tell, read by their ids once for the sheet", async (t) => {
	const placed = { kind: "change", topic: "setPlace", refs: { changeSetIds: ["c_old"], origin: "user" }, counts: { changes: 1 } };
	const old = { changeSetId: "c_old", cursor: 0, command: "setPlace", label: "Placed 4 photos", origin: "user", revertsChangeSetId: null, minnexItemIds: ["m1", "m2", "m3", "m4"], personIds: [], createdAt: "2026-08-02T09:00:00.000Z" };
	const { asked, row } = await openPage(t, (answers) => {
		const feed = answers["/intent/changes"];
		answers["/intent/changes"] = (params) => (params.has("ids") ? { cursor: 0, changeSets: params.get("ids").split(",").includes("c_old") ? [old] : [] } : feed);
		answers["/work/work_a"].work.reasons = [named, placed];
	});
	const byIds = () => asked.filter((path) => path.startsWith("/intent/changes?ids="));
	assert.deepEqual(byIds(), [], "the page itself reads no change by its id");
	click(row("work:work_a").querySelector("[data-line]"));
	await settle();
	const sheet = body.querySelector(".app-modal.ad-sheet");
	const why = [...sheet.querySelectorAll('[data-part="why"] p')];
	assert.deepEqual(why.map((p) => p.firstChild.text), ["Triggered by: “Named 2 faces: Anna”. ", "Triggered by: “Placed 4 photos on the map”."]);
	assert.ok(why[0].querySelector("[data-show-change]"), "a change told in What was done has the way to its line");
	assert.equal(why[1].querySelector("[data-show-change]"), null, "one read by its id has none");
	assert.deepEqual(byIds().map((path) => new URLSearchParams(path.split("?")[1]).get("ids")), ["c_old"], "only the change What was done does not tell");
	t.mock.timers.tick(3000);
	await settle();
	t.mock.timers.tick(3000);
	await settle();
	assert.ok(asked.filter((path) => path === "/work/work_a").length >= 3, "the sheet follows the work");
	assert.equal(byIds().length, 1, "and reads the change once");
	click(sheet.querySelector("[data-modal-close]"));
	t.mock.timers.reset();
});

test("going to another page from an import opened from a work's Details closes both sheets", async (t) => {
	const imported = { kind: "import", topic: "neighbour_places", refs: { importJobId: "imp1" }, counts: {} };
	const { went, row } = await openPage(t, (answers) => {
		answers["/work"].work = [work("work_a", [imported])];
		answers["/work/work_a"] = { work: { ...work("work_a", [imported]), steps: [], completedAt: null, photos: { count: 10, wholeLibrary: false } } };
		answers["/jobs/imp1"] = { job: { jobId: "imp1", type: "import", name: "Family", state: "running", createdAt: "2026-10-03T10:00:00.000Z", completedAt: null } };
		answers["/jobs/imp1/tallies"] = { jobState: "running", phase: "reading", sourceFolders: [{ name: "Family", location: "D:\\Family" }], found: 8, previewed: 2, startedAt: "2026-10-03T10:00:01.000Z" };
	});
	click(row("work:work_a").querySelector("[data-line]"));
	await settle();
	click(body.querySelector(".app-modal [data-open-import]"));
	await settle();
	const sheets = () => [...body.querySelectorAll(".app-modal.ad-sheet")];
	assert.equal(sheets().length, 2, "the import's sheet opens over the work's");
	click(sheets()[1].querySelector("[data-modal-close]"));
	assert.equal(sheets().length, 1, "closing it comes back to the work's sheet");

	click(sheets()[0].querySelector("[data-open-import]"));
	await settle();
	click(sheets()[1].querySelector("[data-watch]"));
	assert.deepEqual(went, ["/incoming?job=imp1"], "Watch them arrive goes to Incoming");
	assert.equal(sheets().length, 0, "with no sheet left over it");
	assert.equal(body.classList.contains("app-modal-open"), false);
	t.mock.timers.reset();
});

test("the Pipeline tab of an import's sheet maps the job the import goes on in, and follows it until it ends", async (t) => {
	const imported = { kind: "import", topic: "neighbour_places", refs: { importJobId: "imp1" }, counts: {} };
	const plan = {
		nodes: [{ stageId: "discovery", displayName: "Discover Files", executionClass: "streaming-item-worker" }, { stageId: "generate_thumbnails", displayName: "Generate Thumbnails", executionClass: "streaming-item-worker" }],
		edges: [{ fromStageId: "discovery", toStageId: "generate_thumbnails", fieldName: "discovered_file_path", dependencyType: "required" }],
		tiers: [{ index: 0, stageIds: ["discovery"] }, { index: 1, stageIds: ["generate_thumbnails"] }],
	};
	const going = (state, previewed) => ({ job: { jobId: "imp2", type: "import", name: "Family", state, counts: { totalItems: 8 }, resolvedDag: plan, subtasks: [
		{ stageId: "discovery", state: "completed", counts: { total: 8, completed: 8 } },
		{ stageId: "generate_thumbnails", state: state === "running" ? "running" : "completed", counts: { total: 8, completed: previewed } },
	] } });
	const { answers, asked, row } = await openPage(t, (engine) => {
		engine["/work"].work = [work("work_a", [imported])];
		engine["/work/work_a"] = { work: { ...work("work_a", [imported]), steps: [], completedAt: null, photos: { count: 10, wholeLibrary: false } } };
		engine["/jobs/imp1"] = { job: { jobId: "imp1", type: "import", name: "Family", state: "cancelled", createdAt: "2026-10-03T10:00:00.000Z", completedAt: "2026-10-03T10:05:00.000Z", resolvedDag: plan, subtasks: [] } };
		engine["/jobs/imp1/tallies"] = { jobState: "running", continuedBy: "imp2", phase: "reading", sourceFolders: [{ name: "Family", location: "D:\\Family" }], found: 8, previewed: 2, startedAt: "2026-10-03T10:00:01.000Z" };
		engine["/jobs/imp2"] = going("running", 2);
	});
	click(row("work:work_a").querySelector("[data-line]"));
	await settle();
	click(body.querySelector(".app-modal [data-open-import]"));
	await settle();
	const sheet = [...body.querySelectorAll(".app-modal.ad-sheet")][1];
	assert.deepEqual(sheet.querySelectorAll('[role="tab"]').map((tab) => tab.textContent), ["Summary", "Pipeline"], "the map is a tab of every import's sheet");
	const mapReads = () => asked.filter((path) => path === "/jobs/imp2");
	assert.deepEqual(mapReads(), []);

	click(sheet.querySelector('[data-tab="pipeline"]'));
	await settle();
	assert.deepEqual(mapReads(), ["/jobs/imp2"], "the job the import goes on in, not the one that was stopped");
	assert.equal(sheet.querySelector('[data-part="content"]').hidden, true);
	assert.equal(sheet.querySelector(".pm").hidden, false);
	assert.equal(sheet.querySelector('.pm-node[data-step="generate_thumbnails"] .pm-word').textContent, "Working · 25%");
	assert.equal(sheet.querySelector('[data-tab="pipeline"]').getAttribute("aria-selected"), "true");

	answers["/jobs/imp2"] = going("running", 6);
	t.mock.timers.tick(3000);
	await settle();
	assert.equal(mapReads().length, 2, "every few seconds while its tab is shown");
	assert.equal(sheet.querySelector('.pm-node[data-step="generate_thumbnails"] .pm-word').textContent, "Working · 75%");
	answers["/jobs/imp2"] = going("completed", 8);
	t.mock.timers.tick(3000);
	await settle();
	assert.equal(sheet.querySelector('.pm-node[data-step="generate_thumbnails"] .pm-word').textContent, "Done");
	const ended = mapReads().length;
	t.mock.timers.tick(9000);
	await settle();
	assert.equal(mapReads().length, ended, "a job that ended is not read again");
	for (const open of [...body.querySelectorAll(".app-modal [data-modal-close]")].reverse()) click(open);
	t.mock.timers.reset();
});

test("the Details of upkeep that tells no work read only its newest jobs, and a job that ended once is not read again", async (t) => {
	const ids = Array.from({ length: 25 }, (_, index) => `u${index}`);
	const subtasks = [{ stageId: "summarize_days", state: "running", counts: { total: 10, completed: 4, failed: 0 } }];
	const { asked, row } = await openPage(t, (answers) => {
		answers["/work"].work = [];
		answers["/jobs"].jobs = ids.map((jobId) => ({ jobId, type: "enrichment", name: "Updating 10 photos", state: "running", counts: { totalItems: 10, completedItems: 4 } }));
		for (const [index, jobId] of ids.entries()) {
			const ended = index % 2 === 0;
			answers[`/jobs/${jobId}`] = { job: { jobId, type: "enrichment", state: ended ? "completed" : "running", createdAt: "2026-10-03T10:00:00.000Z", startedAt: "2026-10-03T10:00:01.000Z", completedAt: ended ? "2026-10-03T10:05:00.000Z" : null, subtasks } };
		}
	});
	const reads = () => asked.filter((path) => /^\/jobs\/u\d+$/.test(path));
	click(row("upkeep").querySelector("[data-line]"));
	await settle();
	assert.deepEqual(reads(), ids.slice(0, 20).map((jobId) => `/jobs/${jobId}`), "the 20 newest, once each");
	const sheet = body.querySelector(".app-modal.ad-sheet");
	assert.match(sheet.querySelector('[data-part="photos"]').textContent, /It runs in 25 parts; the steps above add up the 20 newest\./);
	assert.match(sheet.querySelector('[data-part="steps"] .ad-num').textContent, /^80 of 200 photos/, "the steps add up the jobs read");
	const before = reads().length;
	t.mock.timers.tick(3000);
	await settle();
	assert.deepEqual(reads().slice(before), ids.slice(0, 20).filter((_, index) => index % 2 === 1).map((jobId) => `/jobs/${jobId}`), "the next read leaves out the jobs that ended");

	click(sheet.querySelector('[data-tab="pipeline"]'));
	await settle();
	const newest = () => asked.filter((path) => path === "/jobs/u0").length;
	assert.equal(newest(), 2, "the map shows the newest of its jobs, also one that ended");
	assert.equal(sheet.querySelectorAll("[data-map-job] option").length, 20, "and any other of the jobs read can be chosen");
	assert.equal(sheet.querySelector(".pm-scroll").textContent, "This job has no steps to show.");
	t.mock.timers.tick(9000);
	await settle();
	assert.equal(newest(), 2, "a job that ended is read for the map once");
	click(sheet.querySelector("[data-modal-close]"));
	t.mock.timers.reset();
});

test("the Pipeline tab of a work's Details maps the steps of its newest job, follows them, and shows another of its jobs when chosen", async (t) => {
	/** A job of the copies work: the copy pass and the merge after it, how far each is. */
	const snapshot = (jobId, name, merging) => ({
		job: {
			jobId, type: "enrichment", name, state: "running", counts: { totalItems: 6 }, peerPriorityOverrides: null,
			resolvedDag: {
				nodes: [{ stageId: "detect_duplicates", displayName: "Detect Copies", executionClass: "convergence-sweep" }, { stageId: "fuse_metadata", displayName: "Merge Values", executionClass: "convergence-sweep" }],
				edges: [{ fromStageId: "detect_duplicates", toStageId: "fuse_metadata", fieldName: "file_copy_membership", dependencyType: "required" }],
				tiers: [{ index: 0, stageIds: ["detect_duplicates"] }, { index: 1, stageIds: ["fuse_metadata"] }],
			},
			subtasks: [
				{ stageId: "detect_duplicates", state: "completed", counts: { total: 6, completed: 6 }, waiting: null },
				{ stageId: "fuse_metadata", state: merging ? "running" : "pending", counts: { total: 6, ready: merging ? 0 : 6, active: merging ? 6 : 0 }, waiting: merging ? null : "turn" },
			],
		},
	});
	const { answers, asked, row } = await openPage(t, (engine) => {
		engine["/work/work_b"] = { work: { ...work("work_b", [copies], { openJobIds: ["e2", "e3"] }), steps: [], completedAt: null, photos: { count: 10, wholeLibrary: false } } };
		engine["/jobs/e2"] = snapshot("e2", "Joining 4 copies", true);
		engine["/jobs/e3"] = snapshot("e3", "Joining 6 copies", false);
	});
	click(row("work:work_b").querySelector("[data-line]"));
	await settle();
	const sheet = body.querySelector(".app-modal.ad-sheet");
	assert.deepEqual(sheet.querySelectorAll('[data-part="tabs"] [role="tab"]').map((tab) => tab.textContent), ["Steps", "Pipeline"]);
	const jobReads = () => asked.filter((path) => /^\/jobs\/e\d$/.test(path));
	assert.deepEqual(jobReads(), [], "its jobs are read only for the map");

	click(sheet.querySelector('[data-tab="pipeline"]'));
	await settle();
	assert.deepEqual(jobReads(), ["/jobs/e3"], "the newest job that runs it");
	assert.equal(sheet.querySelector('[data-part="details"]').hidden, true);
	assert.equal(sheet.querySelector("[data-map]").hidden, false);
	assert.ok(sheet.classList.contains("ad-wide"), "the sheet takes the width the map needs");
	const merge = () => sheet.querySelector('.pm-node[data-step="fuse_metadata"]');
	assert.equal(merge().querySelector(".pm-word").textContent, "Queued · 6 ready");
	assert.deepEqual(sheet.querySelectorAll(".aw-jobs option").map((option) => [option.getAttribute("value"), option.textContent, option.hasAttribute("selected")]), [["e3", "Joining 6 copies", true], ["e2", "Job 2", false]]);

	answers["/jobs/e3"] = snapshot("e3", "Joining 6 copies", true);
	const svg = sheet.querySelector(".pm-svg");
	t.mock.timers.tick(3000);
	await settle();
	assert.equal(merge().querySelector(".pm-word").textContent, "Working · 6 in progress", "the map follows its job");
	assert.equal(sheet.querySelector(".pm-svg"), svg, "in place");

	const select = sheet.querySelector("[data-map-job]");
	select.value = "e2";
	for (let el = select; el; el = el.parentElement) for (const listener of el.listeners.get("change") ?? []) listener({ target: select });
	await settle();
	assert.equal(jobReads().at(-1), "/jobs/e2", "the job chosen is read");
	assert.deepEqual(sheet.querySelectorAll(".aw-jobs option").map((option) => option.textContent), ["Joining 6 copies", "Joining 4 copies"]);

	click(sheet.querySelector('[data-tab="does"]'));
	const before = jobReads().length;
	t.mock.timers.tick(9000);
	await settle();
	assert.equal(jobReads().length, before, "the map reads nothing while its tab is not shown");
	assert.equal(sheet.classList.contains("ad-wide"), false);
	click(sheet.querySelector("[data-modal-close]"));
	t.mock.timers.reset();
});

/** An export job as the engine lists it, and the engine's report of it. */
const exportJob = (jobId, state = "running") => ({ jobId, type: "enrichment", name: "Export to Out", state, counts: { totalItems: 40, completedItems: 10 }, export: { targetFolder: "D:\\Out" } });
const exportAnswer = (state, counts = {}, extra = {}) => ({ jobId: "x1", runJobId: "x1", state, targetFolder: "D:\\Out", counts: { items: 10, files: 12, written: 10, failed: 1, notWritten: 2, notExported: 0, ...counts }, failed: [{ minnexItemId: "m1", message: "The disk of the export folder is full.", files: [{ folder: "2019", name: "a.jpg" }, { folder: "2019", name: "a.mov" }] }], notExported: [], canRetry: state !== "running", createdAt: "2026-11-01T10:00:00.000Z", completedAt: state === "running" ? null : "2026-11-01T10:05:00.000Z", ...extra });

test("an export's line has Details, Pause and Cancel, and Cancel asks first", async (t) => {
	const { asked, row } = await openPage(t, (answers) => {
		answers["/work"].work = [];
		answers["/jobs"].jobs = [exportJob("x1")];
	});
	const line = row("export:x1");
	assert.equal(line.querySelector("b").textContent, "Exporting to D:\\Out");
	assert.equal(line.querySelector(".act-run-text > .act-dim").textContent, "10 of 40");
	const buttons = [...line.querySelector(".act-run-acts").children];
	assert.deepEqual(buttons.map((button) => button.textContent), ["Details", "Pause", "Cancel"]);
	assert.equal(line.querySelector("[data-cancel]").dataset.tip, "Stop the export. The files written so far stay in the folder.");

	click(line.querySelector("[data-cancel]"));
	await settle();
	const sheet = body.querySelector(".app-modal");
	assert.equal(sheet.querySelector(".app-modal-title b").textContent, "Cancel this export?");
	assert.equal(sheet.querySelector(".app-modal-title span").textContent, "D:\\Out");
	assert.equal(sheet.querySelector(".app-modal-body").textContent, "The files written so far stay in the folder. The rest is not written.");
	assert.ok(!asked.some((path) => path.startsWith("PATCH")), "nothing is sent before the answer");
	click(sheet.querySelector("[data-modal-close]"));
	assert.ok(!asked.some((path) => path.startsWith("PATCH")), "Keep exporting sends nothing");

	click(line.querySelector("[data-cancel]"));
	await settle();
	click(body.querySelector(".app-modal [data-cancel-go]"));
	await settle();
	assert.deepEqual(asked.filter((path) => path.startsWith("PATCH")), ["PATCH /jobs/x1/cancel"]);
	assert.equal(body.querySelector(".app-modal"), null, "the question closed");
	t.mock.timers.reset();
});

test("an ended export is listed under Exports with its report, and Try these again runs its failed files again", async (t) => {
	const { answers, asked, host, said } = await openPage(t, (answers) => {
		answers["/work"].work = [];
		answers["/jobs"].jobs = [];
		answers["/exports"] = { exports: [{ ...exportAnswer("completed_with_errors"), failed: undefined, notExported: undefined, canRetry: undefined }] };
		answers["/exports/x1"] = exportAnswer("completed_with_errors");
	});
	const section = host.querySelector(".act-exports");
	assert.equal(section.hidden, false);
	const [entry] = section.querySelectorAll("li");
	assert.equal(entry.querySelector(".act-what").textContent, "Export to D:\\Out · 10 of 12 files written · 2 could not be written");
	const open = entry.querySelector("[data-report]");
	assert.equal(open.textContent, "Open report");

	click(open);
	await settle();
	const sheet = body.querySelector(".app-modal.exr-sheet");
	assert.equal(sheet.querySelector(".app-modal-title b").textContent, "Export");
	assert.equal(sheet.querySelector(".app-modal-title span").textContent, "D:\\Out");
	assert.deepEqual([...sheet.querySelectorAll(".exr-lines li")].map((li) => li.textContent), ["10 of 12 files written", "2 files could not be written"]);
	assert.deepEqual([...sheet.querySelectorAll(".exr-sec h3")].map((h) => h.textContent), ["Failed files"]);
	assert.deepEqual([...sheet.querySelectorAll(".exr-files li")].map((li) => [li.querySelector(".exr-path").textContent, li.querySelector(".exr-why").textContent]), [
		["2019/a.jpg", "The disk of the export folder is full."],
		["2019/a.mov", "The disk of the export folder is full."],
	]);
	const reads = () => asked.filter((path) => path === "/exports/x1").length;
	t.mock.timers.tick(3000);
	await settle();
	assert.equal(reads(), 1, "an ended export is not read again");

	click(sheet.querySelector("[data-retry]"));
	await settle();
	assert.ok(asked.includes('POST /jobs/x1/rerun {"scope":"failed"}'), `the export job's failed files are run again: ${asked.filter((path) => path.startsWith("POST"))}`);
	assert.equal(body.querySelector(".app-modal.exr-sheet"), null, "the report closed");
	assert.deepEqual(said, ["Trying 2 files again."]);

	// The run of the failed files is the export's line while it runs; the report follows it, then shows no failure.
	answers["/jobs"].jobs = [{ ...exportJob("job_rerun"), type: "rerun" }];
	answers["/exports/job_rerun"] = exportAnswer("running", { written: 11, failed: 0, notWritten: 0 }, { runJobId: "job_rerun", failed: [] });
	t.mock.timers.tick(20_000);
	await settle();
	const line = [...host.querySelectorAll(".act-running > li")].find((el) => el.dataset.key === "export:job_rerun");
	assert.equal(line.querySelector("b").textContent, "Exporting to D:\\Out");
	click(line.querySelector("[data-line]"));
	await settle();
	const following = body.querySelector(".app-modal.exr-sheet");
	assert.deepEqual([...following.querySelectorAll(".exr-lines li")].map((li) => li.textContent), ["11 of 12 files written"]);
	answers["/exports/job_rerun"] = exportAnswer("completed", { written: 12, failed: 0, notWritten: 0 }, { runJobId: "job_rerun", failed: [], canRetry: false });
	t.mock.timers.tick(3000);
	await settle();
	assert.deepEqual([...following.querySelectorAll(".exr-lines li")].map((li) => li.textContent), ["12 files written"], "the report follows the run while it runs");
	assert.equal(following.querySelectorAll(".exr-sec").length, 0, "and then shows no failure");
	assert.equal(following.querySelector("[data-retry]"), null);
	click(following.querySelector("[data-modal-close]"));
	t.mock.timers.reset();
});

test("an export that ends while the list of exports cannot be read is listed under Exports at a later read", async (t) => {
	const { answers, host } = await openPage(t, (answers) => {
		answers["/work"].work = [];
		answers["/jobs"].jobs = [exportJob("x1")];
	});
	const section = host.querySelector(".act-exports");
	assert.equal(section.hidden, true, "no export has ended yet");

	// The export ends, and the read of the exports that follows fails.
	answers["/jobs"].jobs = [];
	delete answers["/exports"];
	t.mock.timers.tick(20_000);
	await settle();
	assert.equal(host.querySelector(".act-running"), null, "the export left Now");
	assert.equal(section.hidden, true);

	// The exports can be read again: the next read asks for them, though no job started or ended since.
	answers["/exports"] = { exports: [{ ...exportAnswer("completed"), counts: { items: 10, files: 12, written: 12, failed: 0, notWritten: 0, notExported: 0 }, failed: undefined, notExported: undefined, canRetry: undefined }] };
	t.mock.timers.tick(20_000);
	await settle();
	assert.equal(section.hidden, false, "the export that ended is listed");
	assert.equal(section.querySelectorAll("li").length, 1);
	t.mock.timers.reset();
});

test("Direction A Now layout elevates active imports, shows pending Pause/Resume, and collapses queued tasks without bars", async (t) => {
	const { answers, host } = await openPage(t, (engine) => {
		const impJob = { jobId: "imp_hero", type: "import", name: "Archive", state: "running", counts: { totalItems: 1000, completedItems: 300 }, subtasks: [{ stageId: "metadata_extraction", state: "running", counts: { total: 1000, completed: 400 } }, { stageId: "generate_thumbnails", state: "running", counts: { total: 1000, completed: 300 } }] };
		engine["/jobs"].jobs = [impJob, job("work_a_job", "work_a")];
		engine["/imports/recent"] = { imports: [{ job: { jobId: "imp_hero", type: "import", name: "Archive", state: "running", createdAt: "2026-10-03T10:00:00.000Z" }, summary: { jobState: "running", phase: "reading", sourceFolders: [{ name: "Archive", location: "D:\\Archive" }], found: 1000, previewed: 300, arrivalSeq: 0 }, own: null }] };
		engine["/work"].work = [
			work("work_a", [named]),
			work("q1", [{ kind: "library", topic: "unmapped_1", refs: {}, counts: {} }], { state: "queued", openJobIds: [], startedAt: null, progress: null }),
			work("q2", [{ kind: "library", topic: "unmapped_2", refs: {}, counts: {} }], { state: "queued", openJobIds: [], startedAt: null, progress: null }),
			work("q3", [{ kind: "library", topic: "map_data", refs: {}, counts: {} }], { state: "waiting", waiting: { code: "restart" }, openJobIds: [] }),
		];
	});

	const hero = host.querySelector(".act-hero-list > li.act-hero-card");
	assert.ok(hero, "active photo import renders in an elevated hero card");
	assert.match(hero.querySelector(".act-run-text > .act-dim").textContent, /300 of 1,000 thumbnails ready/);
	assert.match(hero.querySelector("[data-active-line]").textContent, /Currently working on:/);

	// Running background section contains only active work_a (not queued/waiting).
	assert.equal(host.querySelector(".act-bg-count").textContent, "1");
	assert.deepEqual([...host.querySelectorAll(".act-running > li")].map((el) => el.dataset.key), ["work:work_a"]);

	// Queued tasks are collapsed in a single disclosure strip with no empty progress bars.
	const toggle = host.querySelector("[data-toggle-queued]");
	assert.ok(toggle);
	assert.equal(toggle.getAttribute("aria-expanded"), "false");
	assert.match(toggle.textContent, /3 queued background tasks/);
	assert.match(toggle.textContent, /Library maintenance \(2\)/);
	assert.equal(host.querySelectorAll(".act-queued-strip .act-bar").length, 0);

	// Expand shows deduplicated ×N badges and calm notes, still no progress bars.
	click(toggle);
	const expandedRows = [...host.querySelectorAll(".act-queued-row")];
	assert.equal(expandedRows.length, 2);
	assert.equal(expandedRows[0].querySelector(".act-queued-badge").textContent, "×2");
	assert.equal(expandedRows[0].querySelector(".act-queued-note").textContent, "Waiting for active import");
	assert.equal(expandedRows[1].querySelector(".act-queued-note").textContent, "Will run after the next restart");
	assert.equal(host.querySelectorAll(".act-queued-list .act-bar").length, 0);

	// Pending Pause button shows Pausing… while waiting for sidecar confirmation.
	const pauseBtn = hero.querySelector("[data-pause]");
	click(pauseBtn);
	assert.equal(pauseBtn.textContent, "Pausing…");
	assert.equal(pauseBtn.disabled, true);
	answers["/jobs"].jobs[0].state = "paused";
	t.mock.timers.tick(3000);
	await settle();
	assert.equal(hero.querySelector("[data-pause]").textContent, "Resume");
	assert.equal(hero.querySelector("[data-pause]").disabled, false);
	t.mock.timers.reset();
});

test("Import Details status card shows live active-stage summary while working", async (t) => {
	const imported = { kind: "import", topic: "neighbour_places", refs: { importJobId: "imp_live" }, counts: {} };
	const { row } = await openPage(t, (engine) => {
		engine["/work"].work = [work("work_a", [imported])];
		engine["/work/work_a"] = { work: { ...work("work_a", [imported]), steps: [], completedAt: null, photos: { count: 10, wholeLibrary: false } } };
		engine["/jobs/imp_live"] = { job: { jobId: "imp_live", type: "import", name: "Archive", state: "running", createdAt: "2026-10-03T10:00:00.000Z", completedAt: null, subtasks: [{ stageId: "metadata_extraction", state: "running", counts: { total: 1000, completed: 400 } }, { stageId: "generate_thumbnails", state: "running", counts: { total: 1000, completed: 250 } }] } };
		engine["/jobs/imp_live/tallies"] = { jobState: "running", phase: "reading", sourceFolders: [{ name: "Archive", location: "D:\\Archive" }], found: 1000, read: 400, previewed: 250, photos: { total: 1000, previewed: 250 }, failed: 0, blocked: 0, startedAt: "2026-10-03T10:00:01.000Z" };
		engine["/jobs/imp_live/tracks"] = { workouts: null, locations: null };
		engine["/imports/imp_live/problems"] = { failed: { total: 0, files: [] }, stepsFailed: [], missingFolders: [], room: null };
	});
	click(row("work:work_a").querySelector("[data-line]"));
	await settle();
	click(body.querySelector(".app-modal [data-open-import]"));
	await settle();
	const sheet = [...body.querySelectorAll(".app-modal.ad-sheet")][1];
	const summary = sheet.querySelector('[data-testid="import-active-summary"]');
	assert.ok(summary);
	assert.equal(summary.textContent, "Currently working on: Metadata, Thumbnails");
	for (const open of [...body.querySelectorAll(".app-modal [data-modal-close]")].reverse()) click(open);
	t.mock.timers.reset();
});

test("ended import sheet renders compact unfinished steps with per-step Try again and clears only the retried step", async (t) => {
	const imported = { kind: "import", topic: "neighbour_places", refs: { importJobId: "imp_fail" }, counts: {} };
	const { answers, asked, said, row } = await openPage(t, (engine) => {
		engine["/work"].work = [work("work_a", [imported])];
		engine["/work/work_a"] = { work: { ...work("work_a", [imported]), steps: [], completedAt: null, photos: { count: 10, wholeLibrary: false } } };
		engine["/jobs/imp_fail"] = { job: { jobId: "imp_fail", type: "import", name: "Phone", state: "completed_with_errors", createdAt: "2026-10-03T10:00:00.000Z", completedAt: "2026-10-03T10:05:00.000Z", subtasks: [] } };
		engine["/jobs/imp_fail/tallies"] = { jobState: "completed_with_errors", phase: "done", sourceFolders: [{ name: "Phone", location: "D:\\Phone" }], found: 10, read: 10, previewed: 10, photos: { total: 10, previewed: 10 }, failed: 0, blocked: 0, startedAt: "2026-10-03T10:00:01.000Z" };
		engine["/jobs/imp_fail/tracks"] = { workouts: null, locations: null };
		engine["/imports/imp_fail/problems"] = {
			failed: { total: 0, files: [] },
			stepsFailed: [
				{ stage: "detect_sensitivity", items: 91423, waiting: 0 },
				{ stage: "embed_image", items: 0, waiting: 3 },
			],
			missingFolders: [],
			room: null,
		};
		engine["/jobs/job_rerun"] = { job: { jobId: "job_rerun", type: "rerun", state: "running", subtasks: [] } };
	});
	click(row("work:work_a").querySelector("[data-line]"));
	await settle();
	click(body.querySelector(".app-modal [data-open-import]"));
	await settle();
	const sheet = [...body.querySelectorAll(".app-modal.ad-sheet")][1];
	const section = sheet.querySelector('[data-testid="import-unfinished-steps"]');
	assert.ok(section, "unfinished steps section is shown");
	assert.equal(section.querySelector("[data-retrysteps]"), null, "no section-wide retry button remains");
	const items = [...section.querySelectorAll("li")];
	assert.deepEqual(items.map((li) => [li.dataset.step, li.querySelector("b").textContent, li.querySelector(".ad-unfinished-text").textContent, li.querySelector("[data-retry-step]").textContent]), [
		["detect_sensitivity", "Sensitivity scan", "Sensitivity scan·91,423 photos", "Try again"],
		["embed_image", "Visual search", "Visual search·3 photos waiting for the model runtime", "Try again"],
	]);
	assert.doesNotMatch(section.textContent, /The photos opened fine|not finished\.|Try again runs|nudity|nsfw/i);

	// Clicking Try again on Sensitivity check disables both step buttons and posts a stage-scoped failed rerun.
	click(section.querySelector('[data-retry-step="detect_sensitivity"]'));
	await settle();
	assert.ok(asked.includes('POST /jobs/imp_fail/rerun {"scope":"failed","stage":"detect_sensitivity"}'), `posts step-scoped failed rerun: ${asked.filter((p) => p.startsWith("POST"))}`);
	const during = [...sheet.querySelectorAll("[data-retry-step]")];
	assert.ok(during.every((btn) => btn.disabled), "all step retry buttons disable while one retry runs");
	assert.equal(sheet.querySelector('[data-retry-step="detect_sensitivity"]').textContent, "Trying again…");
	assert.equal(sheet.querySelector('[data-retry-step="embed_image"]').textContent, "Try again");

	// Complete the rerun and clear only detect_sensitivity in problems.
	answers["/jobs/job_rerun"] = { job: { jobId: "job_rerun", type: "rerun", state: "completed", subtasks: [] } };
	answers["/imports/imp_fail/problems"] = {
		failed: { total: 0, files: [] },
		stepsFailed: [{ stage: "embed_image", items: 0, waiting: 3 }],
		missingFolders: [],
		room: null,
	};
	t.mock.timers.tick(1500);
	await settle();
	assert.deepEqual([...sheet.querySelectorAll('[data-testid="import-unfinished-steps"] li')].map((li) => li.dataset.step), ["embed_image"], "cleared step row disappears while remaining step stays");
	assert.equal(said.at(-1), "Sensitivity scan: finished.");
	assert.equal(sheet.querySelector('[data-retry-step="embed_image"]').disabled, false, "remaining button re-enables");

	// Clicking Try again on a waiting-only step posts scope: "pending" for that stage.
	answers["/jobs/job_rerun"] = { job: { jobId: "job_rerun", type: "rerun", state: "completed", subtasks: [] } };
	answers["/imports/imp_fail/problems"] = { failed: { total: 0, files: [] }, stepsFailed: [], missingFolders: [], room: null };
	click(sheet.querySelector('[data-retry-step="embed_image"]'));
	await settle();
	assert.ok(asked.includes('POST /jobs/imp_fail/rerun {"scope":"pending","stage":"embed_image"}'), "waiting-only step retries with pending scope");
	t.mock.timers.tick(1500);
	await settle();
	assert.equal(sheet.querySelector('[data-testid="import-unfinished-steps"]'), null, "section list disappears once every step is cleared");
	assert.equal(said.at(-1), "Visual search: finished.");

	for (const open of [...body.querySelectorAll(".app-modal [data-modal-close]")].reverse()) click(open);
	t.mock.timers.reset();
});

test("running and undone import sheets omit per-step Try again buttons", async (t) => {
	const imported = { kind: "import", topic: "neighbour_places", refs: { importJobId: "imp_run" }, counts: {} };
	const { answers, row } = await openPage(t, (engine) => {
		engine["/work"].work = [work("work_a", [imported])];
		engine["/work/work_a"] = { work: { ...work("work_a", [imported]), steps: [], completedAt: null, photos: { count: 10, wholeLibrary: false } } };
		engine["/jobs/imp_run"] = { job: { jobId: "imp_run", type: "import", name: "Phone", state: "running", createdAt: "2026-10-03T10:00:00.000Z", completedAt: null, subtasks: [] } };
		engine["/jobs/imp_run/tallies"] = { jobState: "running", phase: "reading", sourceFolders: [{ name: "Phone", location: "D:\\Phone" }], found: 10, read: 10, previewed: 5, photos: { total: 10, previewed: 5 }, failed: 0, blocked: 0, startedAt: "2026-10-03T10:00:01.000Z" };
		engine["/jobs/imp_run/tracks"] = { workouts: null, locations: null };
		engine["/imports/imp_run/problems"] = { failed: { total: 0, files: [] }, stepsFailed: [{ stage: "detect_sensitivity", items: 4, waiting: 0 }], missingFolders: [], room: null };
	});
	click(row("work:work_a").querySelector("[data-line]"));
	await settle();
	click(body.querySelector(".app-modal [data-open-import]"));
	await settle();
	const sheet = [...body.querySelectorAll(".app-modal.ad-sheet")][1];
	assert.equal(sheet.querySelector('[data-testid="import-unfinished-steps"] li').dataset.step, "detect_sensitivity");
	assert.equal(sheet.querySelector("[data-retry-step]"), null, "running import omits Try again buttons");

	// When the import is undone, neither the unfinished steps section nor Try again is shown.
	answers["/jobs/imp_run"].job.state = "completed_with_errors";
	answers["/jobs/imp_run"].job.completedAt = "2026-10-03T10:05:00.000Z";
	answers["/jobs/imp_run/tallies"] = { ...answers["/jobs/imp_run/tallies"], jobState: "completed_with_errors", undone: { photos: 10, keptChanged: 0, keptShared: 0 } };
	t.mock.timers.tick(10_000);
	await settle();
	assert.equal(sheet.querySelector('[data-testid="import-unfinished-steps"]'), null, "undone import hides unfinished steps");
	assert.equal(sheet.querySelector("[data-retry-step]"), null, "undone import omits Try again buttons");

	for (const open of [...body.querySelectorAll(".app-modal [data-modal-close]")].reverse()) click(open);
	t.mock.timers.reset();
});

test("Pause all toggles to Resume all and updates background heading when all jobs pause, then posts /jobs/resume-all", async (t) => {
	let resolvePauseAll;
	let resolveResumeAll;
	const { answers, asked, engine, host } = await openPage(t, (state) => {
		state["/jobs"].jobs = [job("work_a_job", "work_a", "running"), job("e2", "work_b", "pending")];
	});
	const origPost = engine.client.post;
	engine.client.post = (path, payload) => {
		if (path === "/jobs/pause-all") {
			asked.push("POST /jobs/pause-all");
			return new Promise((resolve) => {
				resolvePauseAll = resolve;
			});
		}
		if (path === "/jobs/resume-all") {
			asked.push("POST /jobs/resume-all");
			return new Promise((resolve) => {
				resolveResumeAll = resolve;
			});
		}
		return origPost(path, payload);
	};

	const pauseAllBtn = host.querySelector('[data-testid="activity-pause-all"]');
	assert.ok(pauseAllBtn, "renders Pause all button in Now header");
	assert.equal(pauseAllBtn.hidden, false);
	assert.equal(pauseAllBtn.textContent, "Pause all");
	assert.equal(pauseAllBtn.dataset.pauseAllMode, "pause");
	assert.equal(pauseAllBtn.disabled, false);
	assert.equal(host.querySelector("[data-now-bg] .act-bg-title").textContent, "Running in background");

	click(pauseAllBtn);
	assert.equal(pauseAllBtn.textContent, "Pausing…");
	assert.equal(pauseAllBtn.disabled, true);
	assert.ok(pauseAllBtn.classList.contains("act-btn-pending"));

	answers["/jobs"].jobs = [job("work_a_job", "work_a", "paused"), job("e2", "work_b", "paused")];
	answers["/work"].work = [work("work_a", [named], { state: "paused" }), work("work_b", [copies], { state: "paused" })];
	resolvePauseAll({ pausedJobIds: ["work_a_job", "e2"], count: 2 });
	await settle();
	assert.ok(asked.includes("POST /jobs/pause-all"));
	assert.equal(pauseAllBtn.hidden, false, "stays visible as Resume all while paused jobs remain");
	assert.equal(pauseAllBtn.textContent, "Resume all");
	assert.equal(pauseAllBtn.dataset.pauseAllMode, "resume");
	assert.equal(pauseAllBtn.disabled, false);
	assert.equal(host.querySelector("[data-now-bg] .act-bg-title").textContent, "Paused in background");

	click(pauseAllBtn);
	assert.equal(pauseAllBtn.textContent, "Resuming…");
	assert.equal(pauseAllBtn.disabled, true);
	assert.ok(pauseAllBtn.classList.contains("act-btn-pending"));

	answers["/jobs"].jobs = [];
	answers["/work"].work = [];
	resolveResumeAll({ resumedJobIds: ["work_a_job", "e2"], count: 2 });
	await settle();
	assert.ok(asked.includes("POST /jobs/resume-all"));
	assert.equal(pauseAllBtn.hidden, true, "hides once no active or paused jobs remain");
	assert.equal(pauseAllBtn.disabled, false);
	t.mock.timers.reset();
});

test("multi-job background work exposes Pause and Resume for all openJobIds on the Activity row and Details modal", async (t) => {
	const { answers, asked, host } = await openPage(t, (state) => {
		state["/jobs"].jobs = [job("e2", "work_b", "running"), job("e3", "work_b", "running")];
		state["/work"].work = [work("work_b", [copies], { state: "running", openJobIds: ["e2", "e3"] })];
		state["/work/work_b"] = { work: work("work_b", [copies], { state: "running", openJobIds: ["e2", "e3"], steps: [] }) };
	});

	const rowPauseBtn = host.querySelector('[data-key="work:work_b"] [data-pause]');
	assert.ok(rowPauseBtn, "renders Pause button on multi-job work row");
	assert.equal(rowPauseBtn.dataset.pause, "e2 e3");
	assert.equal(rowPauseBtn.textContent, "Pause");

	answers["/jobs"].jobs = [job("e2", "work_b", "paused"), job("e3", "work_b", "paused")];
	answers["/work"].work = [work("work_b", [copies], { state: "paused", openJobIds: ["e2", "e3"] })];
	answers["/work/work_b"] = { work: work("work_b", [copies], { state: "paused", openJobIds: ["e2", "e3"], steps: [] }) };
	click(rowPauseBtn);
	await settle();
	assert.ok(asked.includes("PATCH /jobs/e2/pause") && asked.includes("PATCH /jobs/e3/pause"), "pauses all open jobs of the work");
	const rowResumeBtn = host.querySelector('[data-key="work:work_b"] [data-pause]');
	assert.equal(rowResumeBtn.textContent, "Resume");
	assert.equal(rowResumeBtn.dataset.paused, "1");

	// Open Details modal while paused and click Resume there: resumes both open jobs.
	click(host.querySelector('[data-key="work:work_b"] [data-line]'));
	await settle();
	const modal = body.querySelector(".app-modal.ad-sheet");
	const modalPauseBtn = modal.querySelector("[data-pause]");
	assert.ok(modalPauseBtn, "Details modal renders Resume button for multi-job paused work");
	assert.equal(modalPauseBtn.textContent, "Resume");

	answers["/jobs"].jobs = [job("e2", "work_b", "running"), job("e3", "work_b", "running")];
	answers["/work"].work = [work("work_b", [copies], { state: "running", openJobIds: ["e2", "e3"] })];
	answers["/work/work_b"] = { work: work("work_b", [copies], { state: "running", openJobIds: ["e2", "e3"], steps: [] }) };
	click(modalPauseBtn);
	await settle();
	assert.ok(asked.includes("PATCH /jobs/e2/resume") && asked.includes("PATCH /jobs/e3/resume"), "modal Resume resumes all open jobs of the work");

	for (const open of [...body.querySelectorAll(".app-modal [data-modal-close]")].reverse()) click(open);
	t.mock.timers.reset();
});

test("Activity load() calls folders.list() once per pass instead of 3x", async (t) => {
	let folderListCalls = 0;
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const fake = fakeEngine();
	fake.engine.folders = {
		async list() {
			folderListCalls += 1;
			return [{ sourceFolderId: "sf1", name: "Photos", rootPath: "D:\\Photos", photos: 10, missingCount: 0, connection: "connected" }];
		},
	};
	const host = new FakeElement("div");
	body.replaceChildren(host);
	const page = mount(host, { engine: fake.engine, from: { label: "Activity", path: "/activity" }, setAside() {}, status() {}, go() {}, openPhoto() {}, showPhotos() {} });
	page.show({ params: new URLSearchParams() });
	await settle();
	assert.equal(folderListCalls, 1, "folders.list() must be called only once during load()");
	t.mock.timers.reset();
});
