import assert from "node:assert/strict";
import test from "node:test";

import { Element, installDocument } from "./mini-dom.mjs";

// The stage of the photo view laid out on a small document. What the browser's style sheet does is played here by a
// few rules: the details' drawer shows only while they are open, the caption only while they are closed, a phone's
// layout shows only the close button of the toolbar, its dock only with the details closed, and the grab that hides
// the sheet only with them open.
const body = installDocument();
const frames = [];
globalThis.requestAnimationFrame = (step) => frames.push(step);
globalThis.cancelAnimationFrame = (id) => {
	if (id) frames[id - 1] = null;
};
globalThis.matchMedia = () => ({ matches: false });
const flush = () => {
	const steps = frames.splice(0);
	for (const step of steps) step?.();
};

function shown(el) {
	const viewer = el.closest(".viewer");
	const phone = viewer?.dataset.size === "phone";
	const open = viewer?.dataset.details === "open";
	for (let at = el; at && at !== viewer; at = at.parentElement) {
		if (at.hidden || at.style.display === "none") return false;
		if (at.localName === "aside" && !open) return false;
		if (at.matches(".pv-caption") && open) return false;
		if (at.matches(".pv-dock") && (!phone || open)) return false;
		if (at.matches(".pv-grab") && (!phone || !open)) return false;
		if (at.parentElement?.matches(".pv-tools") && phone && !at.matches(".close")) return false;
	}
	return true;
}
Object.defineProperty(Element.prototype, "offsetParent", { configurable: true, get() { return shown(this) ? this.closest(".viewer") : null; } });
Element.prototype.focus = function focus() {
	document.activeElement = this;
};

const { createStage } = await import("../../apps/web/src/photo/stage.mjs");

/** The photo view's elements, in its order, with a stack of three photos in the film strip. */
function mount({ width = 1440, height = 900 } = {}) {
	body.innerHTML = '<div class="viewer pv" data-details="closed"><div class="pv-wall"></div><div class="pic"><div class="picbox"></div></div>'
		+ '<div class="pv-caption"><div class="pv-capbody"><button type="button" class="chip">Anna</button></div></div>'
		+ '<div class="film"><span class="film-l">On top of 3 photos</span><button type="button" class="film-f" data-frame="a"></button><button type="button" class="film-f on" data-frame="b"></button><button type="button" class="film-f" data-frame="c"></button></div>'
		+ '<div class="simstrip" hidden></div><button type="button" class="pv-edge prev"></button><button type="button" class="pv-edge next"></button>'
		+ '<div class="pv-tools"><button type="button" class="pv-tb">Turn left</button><button type="button" class="pv-pill" data-details-toggle>Details</button><button type="button" class="pv-tb close">Close</button></div>'
		+ '<nav class="pv-dock"><button type="button" class="pv-tb">Previous</button><button type="button" class="pv-pill" data-details-toggle>Details</button></nav>'
		+ '<aside><button type="button" class="pv-secbtn">When and where</button></aside><button type="button" class="pv-grab" data-details-toggle></button><div class="pv-safe"></div></div>';
	const viewer = body.querySelector(".viewer");
	Object.assign(viewer, { clientWidth: width, clientHeight: height });
	const caption = viewer.querySelector(".pv-caption");
	const film = viewer.querySelector(".film");
	// The caption is taller beside the photo than under it, and the film strip in it adds its rows. Floating, the date
	// card is as tall as `heights.card` makes it at its width, or as the caption under the photo.
	const heights = { side: 120, wide: 70, card: null };
	Object.defineProperty(caption, "offsetHeight", {
		get() {
			const strip = caption.querySelector(".film");
			if (caption.dataset.form === "card" && heights.card) return heights.card(Number.parseInt(caption.style.width, 10));
			return (caption.dataset.form === "side" ? heights.side : heights.wide) + (strip && strip.style.display !== "none" ? 80 : 0);
		},
	});
	const tools = viewer.querySelector(".pv-tools");
	Object.assign(tools, { offsetLeft: width - 320, offsetTop: 13, offsetWidth: 300, offsetHeight: 48 });
	const aside = viewer.querySelector("aside");
	aside.offsetWidth = 412;
	const state = { ar: 0.75, open: false, chromeHidden: false, ready: true, frames: 3, guess: { place: true, chips: true, live: false }, placed: null };
	const stage = createStage(viewer, {
		box: viewer.querySelector(".picbox"), caption, film, similar: viewer.querySelector(".simstrip"), aside, tools,
		edges: [...viewer.querySelectorAll(".pv-edge")], safe: viewer.querySelector(".pv-safe"), toggles: [...viewer.querySelectorAll(".pv-pill, .pv-grab")],
	}, {
		aspect: () => state.ar,
		detailsOpen: () => state.open,
		chromeHidden: () => state.chromeHidden,
		captionReady: () => state.ready,
		guess: () => state.guess,
		filmCount: () => state.frames,
		onPlaced(where) {
			state.placed = where;
		},
	});
	/** Opens or closes the details as the photo view does: the choice first, then the stage laid out at once. */
	const setDetails = (open) => {
		const focused = viewer.contains(document.activeElement) ? document.activeElement : null;
		state.open = open;
		viewer.dataset.details = open ? "open" : "closed";
		stage.layNow(focused);
	};
	return { viewer, caption, film, aside, tools, stage, state, heights, setDetails };
}

/** The controls the Tab key reaches, in its order. */
const tabOrder = (viewer) => viewer.querySelectorAll("button").filter((el) => el.offsetParent !== null);

test("the film strip sits in the caption beside the photo, and right after the caption anywhere else, before the controls and the details", () => {
	const { viewer, caption, film, aside, stage, state, setDetails } = mount();
	stage.schedule();
	flush();
	assert.equal(viewer.dataset.arrangement, "beside");
	assert.equal(film.parentElement, caption, "a stack of three shows its frames in the caption beside a portrait");

	state.ar = 16 / 9;
	stage.schedule();
	flush();
	assert.equal(viewer.dataset.arrangement, "float");
	assert.equal(film.previousElementSibling, caption, "on the photo the strip follows its caption");
	const order = tabOrder(viewer);
	const first = order.indexOf(viewer.querySelector(".film-f"));
	assert.equal(order[first - 1], viewer.querySelector(".chip"), "the keys reach the frames right after the caption's chips");
	assert.ok(first < order.indexOf(viewer.querySelector(".pv-tools .pv-pill")));

	setDetails(true);
	assert.equal(viewer.dataset.arrangement, "drawer");
	assert.equal(film.previousElementSibling, caption);
	const open = tabOrder(viewer);
	assert.ok(open.indexOf(viewer.querySelector(".film-f")) < open.indexOf(aside.querySelector("button")), "the frames come before the details, not after them");

	// Closed again beside a portrait, the strip goes back into the caption.
	state.ar = 0.75;
	setDetails(false);
	assert.equal(viewer.dataset.arrangement, "beside");
	assert.equal(film.parentElement, caption);
});

test("laid out again in the same arrangement, the film strip stays where it is", () => {
	const { viewer, film, stage, state } = mount();
	state.ar = 16 / 9;
	stage.schedule();
	flush();
	assert.equal(viewer.dataset.arrangement, "float");
	// The caption beside the photo is still weighed with the strip's room in it: the strip is not moved.
	const moves = [];
	const parentOf = () => film.parentElement;
	for (const holder of [viewer, viewer.querySelector(".pv-caption")]) {
		for (const name of ["append", "after", "insertBefore"]) {
			const own = holder[name].bind(holder);
			holder[name] = (...nodes) => {
				if (nodes.includes(film)) moves.push(name);
				return own(...nodes);
			};
		}
	}
	for (let pass = 0; pass < 3; pass++) {
		stage.schedule();
		flush();
	}
	assert.deepEqual(moves, []);
	assert.equal(parentOf(), viewer);
	assert.equal(viewer.querySelectorAll(".film").length, 1);
});

/** Where the stage put the photo. */
const boxOf = (viewer) => {
	const { left, top, width, height } = viewer.querySelector(".picbox").style;
	return { left, top, width, height };
};

test("a new photo on top of a stack is placed with its strip beside it from the first frame, and stays where it is while its details arrive", () => {
	const { viewer, caption, film, stage, state, heights } = mount();
	// The photo shows before its details: the stack's size from its tile, the caption guessed.
	state.ready = false;
	state.frames = 8;
	film.hidden = true;
	stage.layNew("a");
	assert.equal(viewer.dataset.arrangement, "beside", "on a screen wider than it is tall, the strip goes beside the photo");
	assert.equal(caption.style.paddingBottom, "140px", "the strip's two rows and label are kept in the caption before they are drawn");
	const first = boxOf(viewer);
	// The details arrive, the caption taller than guessed, then the strip is drawn in it: the photo stays.
	state.ready = true;
	heights.side = 300;
	stage.schedule();
	flush();
	assert.deepEqual(boxOf(viewer), first);
	film.hidden = false;
	stage.schedule();
	flush();
	assert.deepEqual(boxOf(viewer), first);
	assert.equal(film.parentElement, caption);
	assert.equal(film.dataset.place, "caption");
	assert.equal(caption.style.paddingBottom, "", "drawn, the strip takes its own room");
	// The next photo is placed afresh.
	state.ar = 16 / 9;
	stage.layNew("b");
	assert.equal(viewer.dataset.arrangement, "float", "a 16:9 photo would lose too much beside its strip: it floats its details");
	assert.equal(film.dataset.place, "tray");
});

test("a photo without a stack keeps its place under its caption when the caption arrives shorter than guessed", () => {
	const { viewer, stage, state, heights } = mount();
	state.ar = 16 / 9;
	state.frames = 0;
	state.ready = false;
	stage.layNew("a");
	assert.equal(viewer.dataset.arrangement, "below");
	const first = boxOf(viewer);
	state.ready = true;
	heights.wide = 32;
	stage.schedule();
	flush();
	assert.deepEqual(boxOf(viewer), first, "the room guessed for the caption with its place was kept: nothing moves");
	// A window of another size places it afresh.
	viewer.clientWidth = 1400;
	stage.schedule();
	flush();
	assert.notDeepEqual(boxOf(viewer), first);
});

test("on a phone, a portrait on top of a stack keeps its place when a caption with its place, its region and a trip chip arrives", () => {
	const { viewer, film, stage, state, heights } = mount({ width: 390, height: 844 });
	state.ready = false;
	state.frames = 8;
	state.guess = { place: true, chips: false, live: false };
	film.hidden = true;
	stage.layNew("a");
	assert.equal(viewer.dataset.size, "phone");
	assert.equal(viewer.dataset.arrangement, "below");
	const first = boxOf(viewer);
	// The details arrive: the day, the place, the region and the trip's chip under them, 114 px; then the strip.
	state.ready = true;
	heights.side = 114;
	stage.schedule();
	flush();
	assert.deepEqual(boxOf(viewer), first);
	film.hidden = false;
	stage.schedule();
	flush();
	assert.deepEqual(boxOf(viewer), first);
	// Another photo like it, placed with its details already there, goes to the same place.
	stage.layNew("b");
	assert.deepEqual(boxOf(viewer), first, "the room kept for the caption is the room it takes");
});

test("on a larger screen, a photo outside a stack is placed from the first frame where its caption under it puts it once its details arrive", () => {
	const { viewer, stage, state, heights } = mount();
	// A 4:3 photo loses less than the limit with its caption of one line under it.
	state.ar = 4 / 3;
	state.frames = 0;
	state.ready = false;
	state.guess = { place: false, chips: true, live: false };
	stage.layNew("a");
	assert.equal(viewer.dataset.arrangement, "below", "the caption under the photo is guessed at its one line");
	const first = boxOf(viewer);
	state.ready = true;
	heights.wide = 32;
	stage.schedule();
	flush();
	assert.deepEqual(boxOf(viewer), first);
	stage.layNew("b");
	assert.equal(viewer.dataset.arrangement, "below");
	assert.deepEqual(boxOf(viewer), first, "another photo like it, placed with its details there, goes to the same place");
	// Neither does a window resized and resized back move it elsewhere.
	viewer.clientWidth = 1441;
	stage.schedule();
	flush();
	assert.equal(viewer.dataset.arrangement, "below");
	viewer.clientWidth = 1440;
	stage.schedule();
	flush();
	assert.deepEqual(boxOf(viewer), first);
});

test("with the details open, a stack's strip and Looks like have their rows under the photo before they arrive", () => {
	const { viewer, stage, state, setDetails } = mount();
	state.frames = 8;
	setDetails(true);
	const withRows = boxOf(viewer);
	const similar = viewer.querySelector(".simstrip");
	assert.notEqual(similar.style.top, "", "Looks like is placed while it waits for its photos");
	// Looks like arrives: nothing moves.
	similar.hidden = false;
	stage.schedule();
	flush();
	assert.deepEqual(boxOf(viewer), withRows);
	// A photo that is no stack has the room of the strip.
	state.frames = 0;
	stage.layNew("b");
	assert.ok(Number.parseInt(boxOf(viewer).height, 10) > Number.parseInt(withRows.height, 10));
});

test("with the details open, the film strip's row holds frames for a finger and the line of its label under them", () => {
	globalThis.matchMedia = () => ({ matches: true });
	try {
		const { viewer, film, state, setDetails } = mount();
		state.frames = 8;
		setDetails(true);
		const similar = viewer.querySelector(".simstrip");
		assert.equal(Number.parseInt(similar.style.top, 10) - Number.parseInt(film.style.top, 10), 48 + 22, "frames of 48 px, a line of 22 under them");
		assert.equal(state.placed.size, 48);
	} finally {
		globalThis.matchMedia = () => ({ matches: false });
	}
});

test("with the details open in a sheet too short for their rows, the film strip and Looks like do not show, and the photo has the room", () => {
	const { viewer, film, state, setDetails } = mount({ width: 667, height: 375 });
	state.frames = 8;
	setDetails(true);
	assert.equal(viewer.dataset.size, "phone");
	assert.equal(film.dataset.place, "none");
	assert.equal(viewer.querySelector(".simstrip").dataset.place, "none");
	assert.equal(boxOf(viewer).height, "116px", "the room above the sheet, under the close button");
	// A taller window has room for them again.
	viewer.clientHeight = 844;
	viewer.clientWidth = 390;
	setDetails(true);
	assert.equal(film.dataset.place, "stack");
	assert.equal(viewer.querySelector(".simstrip").dataset.place, undefined);
});

test("a phone on its side lays the photo out as a small window, with its controls at the top; its details still open in a sheet", () => {
	const { viewer, state, stage, setDetails } = mount({ width: 667, height: 375 });
	state.frames = 8;
	stage.layNew("a");
	assert.equal(viewer.dataset.size, "wide", "no dock under the photo");
	assert.equal(viewer.dataset.arrangement, "float");
	assert.deepEqual(boxOf(viewer), { left: "208px", top: "20px", width: "251px", height: "335px" }, "as tall as the screen allows");
	setDetails(true);
	assert.equal(viewer.dataset.size, "phone");
	setDetails(false);
	assert.equal(viewer.dataset.size, "wide");
	// Held upright, it is laid out for a phone.
	viewer.clientWidth = 375;
	viewer.clientHeight = 667;
	stage.schedule();
	flush();
	assert.equal(viewer.dataset.size, "phone");
});

test("floating, a date card too tall for the room above the strip's tray grows wider, and the tray keeps its frames alone when it must", () => {
	// 844 × 390: a portrait on top of 8 floats on a photo 263 × 350, the controls over its top right corner. The tray
	// stands 22 px above the photo's foot, 84 px tall with its label, 62 with its frames alone.
	const { viewer, caption, film, state, stage, heights } = mount({ width: 844, height: 390 });
	state.frames = 8;
	heights.card = (w) => (w < 150 ? 240 : 150);
	stage.layNew("a");
	assert.equal(viewer.dataset.arrangement, "float");
	assert.deepEqual(boxOf(viewer), { left: "291px", top: "20px", width: "263px", height: "350px" });
	assert.equal(caption.style.maxWidth, "201px", "too tall at 118 px, the card takes the width the controls leave it");
	assert.equal(caption.style.top, "40px");
	assert.equal(film.dataset.place, "tray");
	assert.equal(film.style.bottom, "42px");
	assert.equal(state.placed.label, true);
	// Taller still: the tray keeps its frames alone, and the photo stays.
	heights.card = (w) => (w < 150 ? 240 : 230);
	stage.schedule();
	flush();
	assert.equal(caption.style.maxWidth, "201px");
	assert.equal(state.placed.label, false);
	assert.deepEqual(boxOf(viewer), { left: "291px", top: "20px", width: "263px", height: "350px" });
	// A card with no room above any tray: the tray does not show.
	heights.card = () => 300;
	stage.schedule();
	flush();
	assert.equal(film.dataset.place, "none");
	assert.deepEqual(boxOf(viewer), { left: "291px", top: "20px", width: "263px", height: "350px" });
});

test("on a phone, a photo of a stack keeps one place for the visit: another frame takes it, and so does the photo shown again", () => {
	const { viewer, film, stage, state, heights } = mount({ width: 390, height: 844 });
	// Opened from the grid: a 4:3 photo on top of 22, its caption guessed from its tile, taller than it will be.
	state.ar = 4 / 3;
	state.ready = false;
	state.frames = 22;
	state.guess = { place: true, chips: true, live: false };
	film.hidden = true;
	stage.layNew("cover");
	const first = boxOf(viewer);
	state.ready = true;
	heights.side = 60;
	film.hidden = false;
	stage.schedule();
	flush();
	assert.deepEqual(boxOf(viewer), first, "the caption arrives shorter: the photo stays");
	// Planned afresh from the caption as it is, the photo would stand elsewhere.
	stage.layNew("elsewhere");
	assert.notDeepEqual(boxOf(viewer), first, "a photo of its own is placed from its own caption");
	// Another frame of the stack, its details read before it shows, takes the place of the frame shown.
	stage.layNew("cover");
	assert.deepEqual(boxOf(viewer), first, "the photo shown again goes back to its place");
	stage.layNew("frame", { like: "cover" });
	assert.deepEqual(boxOf(viewer), first, "another frame of the same stack and shape does not move");
	stage.layNew("cover", { like: "frame" });
	assert.deepEqual(boxOf(viewer), first);
	stage.layNew("frame");
	assert.deepEqual(boxOf(viewer), first, "the frame keeps the place it had");
	// A frame of another shape is placed for its own shape.
	state.ar = 3 / 4;
	stage.layNew("portrait", { like: "frame" });
	assert.notEqual(boxOf(viewer).height, first.height);
});

test("a photo the details were opened and closed on, or the window resized and resized back, goes back to its place", () => {
	const { viewer, stage, state, heights, setDetails } = mount();
	state.ar = 4 / 3;
	state.frames = 0;
	state.ready = false;
	state.guess = { place: true, chips: true, live: false };
	stage.layNew("a");
	const first = boxOf(viewer);
	state.ready = true;
	heights.wide = 32;
	stage.schedule();
	flush();
	assert.deepEqual(boxOf(viewer), first);
	setDetails(true);
	assert.notDeepEqual(boxOf(viewer), first);
	setDetails(false);
	assert.deepEqual(boxOf(viewer), first);
	viewer.clientWidth = 1200;
	stage.schedule();
	flush();
	assert.notDeepEqual(boxOf(viewer), first);
	viewer.clientWidth = 1440;
	stage.schedule();
	flush();
	assert.deepEqual(boxOf(viewer), first, "at the same window size the photo has the same place");
});

test("the details opening in a sheet on a narrow window give the focus to the grab, not to the page", () => {
	const { viewer, setDetails, stage } = mount({ width: 760, height: 1000 });
	stage.schedule();
	flush();
	assert.equal(viewer.dataset.size, "wide", "760 px is not a phone: the toolbar shows its Details button");
	const pill = viewer.querySelector(".pv-tools .pv-pill");
	pill.focus();
	setDetails(true);
	assert.equal(viewer.dataset.size, "phone", "the sheet is chosen at once, not at the next frame");
	assert.equal(document.activeElement, viewer.querySelector(".pv-grab"));

	// The grab closes them: the focus goes to the toolbar's Details button again.
	setDetails(false);
	assert.equal(viewer.dataset.size, "wide");
	assert.equal(document.activeElement, pill);
});

test("a frame of the film strip in the caption, moved out of it by the layout, gives the focus to the Details button, not to the page", () => {
	const { viewer, caption, film, setDetails, stage, state } = mount();
	stage.schedule();
	flush();
	assert.equal(film.parentElement, caption, "beside a portrait, the stack of three shows its frames in the caption");
	const pill = viewer.querySelector(".pv-tools .pv-pill");
	viewer.querySelector(".film-f").focus();
	setDetails(true);
	assert.equal(viewer.dataset.arrangement, "drawer");
	assert.equal(film.previousElementSibling, caption, "the strip left the caption: the page let go of the focus");
	assert.equal(document.activeElement, pill);

	// The same when a wider photo floats its caption and its strip.
	setDetails(false);
	assert.equal(film.parentElement, caption);
	viewer.querySelector(".film-f").focus();
	state.ar = 16 / 9;
	stage.schedule();
	flush();
	assert.equal(viewer.dataset.arrangement, "float");
	assert.equal(document.activeElement, pill);
});

test("a window narrowed with the details open moves the focus from the hidden toolbar to the grab; focus elsewhere stays", () => {
	const { viewer, setDetails, stage } = mount();
	stage.schedule();
	flush();
	const pill = viewer.querySelector(".pv-tools .pv-pill");
	pill.focus();
	setDetails(true);
	assert.equal(viewer.dataset.size, "wide");
	assert.equal(document.activeElement, pill, "beside the drawer the toolbar stays, and so does the focus");

	viewer.clientWidth = 760;
	viewer.clientHeight = 1000;
	stage.schedule();
	flush();
	assert.equal(viewer.dataset.size, "phone");
	assert.equal(document.activeElement, viewer.querySelector(".pv-grab"));

	// The focus outside the photo view is never taken.
	document.activeElement = body;
	viewer.clientWidth = 1440;
	viewer.clientHeight = 900;
	stage.schedule();
	flush();
	assert.equal(document.activeElement, body);
});

test("chromeless mode expands the photo edge-to-edge across the entire viewport", () => {
	const { viewer, stage, state } = mount({ width: 440, height: 956 });
	state.ar = 4 / 3;
	state.frames = 0;
	state.chromeHidden = true;
	stage.layNow();
	assert.equal(viewer.dataset.arrangement, "float");
	assert.deepEqual(boxOf(viewer), { left: "0px", top: "313px", width: "440px", height: "330px" }, "fills full 440px phone width with zero gutter");
});

test("on a touch phone in landscape, details open in a side drawer respecting safe-area insets instead of crushing the photo vertically", () => {
	globalThis.matchMedia = () => ({ matches: true });
	try {
		const { viewer, aside, state, setDetails } = mount({ width: 932, height: 430 });
		aside.offsetWidth = 336;
		state.ar = 4 / 3;
		state.frames = 0;
		setDetails(true);
		assert.equal(viewer.dataset.size, "wide", "side drawer on wide touch landscape");
		assert.equal(viewer.dataset.landscape, "compact", "compact landscape data attribute synced with JS");
		assert.equal(viewer.dataset.arrangement, "drawer");
		assert.ok(Number.parseInt(boxOf(viewer).height, 10) >= 280, `photo keeps tall landscape height (${boxOf(viewer).height})`);
	} finally {
		globalThis.matchMedia = () => ({ matches: false });
	}
});
