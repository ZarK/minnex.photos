import assert from "node:assert/strict";
import test from "node:test";
import { CARD, clipBox, detailsInSheet, fit, framesThatFit, labelBeside, LIMIT, planDrawer, planStage, sideFilm } from "../../apps/web/src/photo/arrange.mjs";

// The stage of a 1440 × 900 screen: a caption 320 px wide beside the photo, or 104 px tall under it (64 without a
// place), and a film strip 62 px tall. On a screen wider than it is tall the strip belongs in the caption beside the
// photo.
const INSETS = { gutter: 98, top: 78, bottom: 30, gap: 26, edge: 20 };
const desk = ({ ar, place = true, frames = 0, width = 1440, height = 900, ...rest }) => planStage({
	width,
	height,
	ar,
	caption: { besideW: 320, belowH: place ? 104 : 64 },
	strip: { h: frames ? 62 : 0, inCaption: frames > 0 && width > height },
	insets: INSETS,
	...rest,
});
// A phone, 390 × 844: the caption under the photo, as wide as the screen less its margins.
const PHONE = { gutter: 12, top: 64, bottom: 96, gap: 16, edge: 80 };
const phone = ({ ar, belowH = 100, strip = 0, ...rest }) => planStage({
	width: 390,
	height: 844,
	ar,
	caption: { besideW: 320, belowH, belowW: 350 },
	strip: { h: strip, inCaption: false },
	insets: PHONE,
	beside: false,
	card: { share: 1, min: 0 },
	...rest,
});
const areaOf = (box) => box.w * box.h;
const inside = (box, width, height) => box.x >= 0 && box.y >= 0 && box.x + box.w <= width && box.y + box.h <= height;

test("fit gives the largest box of the shape, in whole pixels", () => {
	assert.deepEqual(fit(4 / 3, 1244, 860), { w: 1147, h: 860 });
	assert.deepEqual(fit(16 / 9, 1244, 860), { w: 1244, h: 700 });
	assert.deepEqual(fit(1, -20, 300), { w: 0, h: 0 }, "no room is no box, never a negative one");
	assert.deepEqual(fit(0, 300, 300), { w: 0, h: 0 }, "a photo of no known shape gets no box");
});

test("at 1440 × 900 a portrait with two frames of one scene gets its caption beside, costing about 15%", () => {
	const plan = desk({ ar: 2320 / 3088, frames: 2 });
	assert.equal(plan.arrangement, "beside");
	assert.deepEqual(plan.photo, { x: 250, y: 78, w: 595, h: 792 });
	assert.ok(Math.abs(plan.loss - 0.1518) < 0.001, `loss ${plan.loss}`);
	assert.deepEqual(plan.caption, { x: 871, y: 870, w: 320, anchor: "bottom" }, "the caption stands beside the photo, its foot on the photo's");
	assert.equal(plan.strip, null, "two frames sit in the caption");
});

test("at 1440 × 900 a 16:9 photo with a place gets its caption below, costing about 10.5%", () => {
	const plan = desk({ ar: 16 / 9 });
	assert.equal(plan.arrangement, "below");
	assert.deepEqual({ w: plan.photo.w, h: plan.photo.h }, { w: 1177, h: 662 });
	assert.ok(Math.abs(plan.loss - 0.1052) < 0.001, `loss ${plan.loss}`);
	assert.equal(plan.caption.y, plan.photo.y + plan.photo.h + 26);
	assert.equal(plan.caption.w, plan.photo.w, "the caption is as wide as the photo");
	assert.equal(plan.strip, null);
});

test("at 1440 × 900 a 16:9 photo on top of three photos never gets its strip under it: beside would cost 48%, so the details float on it", () => {
	const plan = desk({ ar: 16 / 9, frames: 3 });
	assert.equal(plan.arrangement, "float");
	assert.ok(Math.abs(plan.loss - 0.4794) < 0.001, `loss ${plan.loss}`);
	assert.deepEqual(plan.photo, { x: 98, y: 100, w: 1244, h: 700 }, "the photo as large as it goes, as without a stack");
	assert.ok(plan.strip.y > plan.photo.y && plan.strip.y < plan.photo.y + plan.photo.h, "the strip on its tray over the photo");
});

test("on a screen wider than it is tall, a stack's strip goes beside the photo or on it, never under it where it would make the photo smaller", () => {
	for (const [width, height] of [[1440, 900], [1920, 1080], [1280, 720], [2560, 1440]]) {
		for (const ar of [9 / 16, 3 / 4, 1, 4 / 3, 3 / 2, 16 / 9]) {
			for (const frames of [2, 8, 93]) {
				const plan = desk({ ar, frames, width, height });
				assert.ok(["beside", "float"].includes(plan.arrangement), `${width}x${height} ar ${ar}: ${plan.arrangement}`);
				if (plan.arrangement === "beside") assert.equal(plan.strip, null, "in the caption, not under the photo");
			}
		}
	}
	assert.equal(desk({ ar: 3 / 4, frames: 8 }).arrangement, "beside", "a portrait on top of eight photos has them beside it");
});

test("at 1440 × 900 a panorama gets its caption below and loses nothing, its stack's strip under the caption too", () => {
	const plan = desk({ ar: 2816 / 848, place: false, frames: 2 });
	assert.equal(plan.arrangement, "below");
	assert.equal(plan.loss, 0);
	assert.deepEqual({ w: plan.photo.w, h: plan.photo.h }, { w: 1244, h: 375 });
	assert.deepEqual({ w: desk({ ar: 2816 / 848, place: false }).photo.w, h: desk({ ar: 2816 / 848, place: false }).photo.h }, { w: 1244, h: 375 }, "as large as without a stack");
	assert.ok(plan.strip.y > plan.caption.y, "the strip under the caption");
});

test("a photo keeps its place while its caption arrives, as long as the caption fits beside it", () => {
	// Placed from what the tile tells: a caption guessed at 150 px beside a portrait.
	const first = planStage({ width: 1440, height: 900, ar: 3 / 4, caption: { besideW: 320, besideH: 150, belowH: 104 }, strip: { h: 0, inCaption: false }, insets: INSETS });
	assert.equal(first.arrangement, "beside");
	const hold = { arrangement: first.arrangement, photo: first.photo };
	for (const besideH of [90, 400, 790]) {
		const later = planStage({ width: 1440, height: 900, ar: 3 / 4, caption: { besideW: 320, besideH, belowH: 104 }, strip: { h: 0, inCaption: false }, insets: INSETS, hold });
		assert.deepEqual(later.photo, first.photo, `a caption of ${besideH} px leaves the photo where it was`);
		assert.equal(later.caption.y, first.photo.y + first.photo.h, "its foot on the photo's");
	}
	const tooTall = planStage({ width: 1440, height: 900, ar: 3 / 4, caption: { besideW: 320, besideH: 900, belowH: 104 }, strip: { h: 0, inCaption: false }, insets: INSETS, hold });
	assert.notEqual(tooTall.arrangement, "beside", "a caption taller than the stage does not stay beside");
});

test("floating, the photo keeps its place whatever arrives; under a caption it keeps it while the caption fits under it", () => {
	const float = desk({ ar: 4 / 3, frames: 93 });
	assert.equal(float.arrangement, "float");
	const shorter = desk({ ar: 4 / 3, frames: 93, place: false, hold: float });
	assert.deepEqual(shorter.photo, float.photo);
	// A 16:9 photo placed with a guessed caption of 104 px: the caption measured at 32 px leaves the photo where it was,
	// though the photo would now be placed 36 px lower.
	const below = desk({ ar: 16 / 9 });
	const measured = planStage({ width: 1440, height: 900, ar: 16 / 9, caption: { besideW: 320, belowH: 32 }, strip: { h: 0, inCaption: false }, insets: INSETS });
	assert.notDeepEqual(measured.photo, below.photo);
	const kept = planStage({ width: 1440, height: 900, ar: 16 / 9, caption: { besideW: 320, belowH: 32 }, strip: { h: 0, inCaption: false }, insets: INSETS, hold: below });
	assert.deepEqual(kept.photo, below.photo);
	assert.equal(kept.caption.y, below.photo.y + below.photo.h + 26);
});

test("on a phone the strip's room under the caption is kept from the first frame, and the photo stays while its caption arrives", () => {
	// Placed before the details arrive: a caption guessed from the tile, and the strip of the stack its tile tells of.
	const first = phone({ ar: 3 / 4, belowH: 104, strip: 72 });
	assert.equal(first.arrangement, "below");
	assert.ok(first.strip.y >= first.caption.y + 104, "the strip under the caption");
	assert.notDeepEqual(phone({ ar: 3 / 4, belowH: 104 }).photo, first.photo, "the strip's room is part of the first placing");
	// The details arrive: the caption is 90 px, not 104; the photo would move without its hold.
	const moved = phone({ ar: 3 / 4, belowH: 90, strip: 72 });
	assert.notDeepEqual(moved.photo, first.photo);
	const kept = phone({ ar: 3 / 4, belowH: 90, strip: 72, hold: first });
	assert.deepEqual(kept.photo, first.photo);
	assert.equal(kept.strip.y, first.photo.y + first.photo.h + 16 + 90 + 8, "the strip under the caption as it is now");
	// A caption that no longer fits under the photo places it again.
	const crowded = phone({ ar: 3 / 4, belowH: 200, strip: 72, hold: first });
	assert.notDeepEqual(crowded.photo, first.photo);
});

test("at 1440 × 900 a 4:3 photo on top of 373 frames would lose about 39% to a caption, so the details float on it", () => {
	const plan = desk({ ar: 4 / 3, place: false, frames: 373 });
	assert.equal(plan.arrangement, "float");
	assert.ok(Math.abs(plan.loss - 0.3864) < 0.001, `loss ${plan.loss}`);
	assert.deepEqual(plan.photo, { x: 147, y: 20, w: 1147, h: 860 }, "the photo as large as it goes, in the middle of the screen");
	assert.deepEqual(plan.caption, { x: 167, y: 40, w: 516, anchor: "top" }, "the date card at the photo's top left");
	assert.deepEqual(plan.strip, { x: 257, y: 858, w: 927, anchor: "bottom", label: true }, "the strip on a tray over the photo's bottom edge, standing on its own bottom edge");
	assert.equal(plan.badge, null, "no Live icon: nothing above the card");
	assert.equal(plan.tools, null, "no controls to place");
});

// A 4:3 photo on top of 373 frames: at 1440 × 900 its details float.
const sail = { ar: 4 / 3, place: false, frames: 373 };

test("floating, a Live Photo's icon sits at the photo's top left, the date card under it", () => {
	const plan = desk({ ...sail, badge: 28 });
	assert.equal(plan.arrangement, "float");
	assert.deepEqual(plan.badge, { x: 167, y: 40 }, "the icon where the card was, in line with it");
	assert.deepEqual(plan.caption, { x: 167, y: 76, w: 516, anchor: "top" }, "the card 8 px under the icon's 28");
	assert.ok(plan.caption.y >= plan.badge.y + 28, "the card never covers the icon");
});

test("floating, the controls go on the photo's top right corner when the date card keeps room beside them", () => {
	const tools = { x: 1117, y: 13, w: 310, h: 50 };
	const plan = desk({ ...sail, tools });
	assert.deepEqual(plan.tools, { x: 964, y: 40 }, "20 px in from the photo's top right corner");
	assert.equal(plan.caption.w, 516, "a card of 45% of the photo is clear of them");
	assert.ok(plan.caption.x + plan.caption.w + 12 <= plan.tools.x);
	assert.equal(plan.tools.x + tools.w + 20, plan.photo.x + plan.photo.w, "on the photo, as far in as the card");
});

test("floating on a narrow photo, the controls keep their place, and the date card stays clear of them", () => {
	// A portrait at 900 × 700 floats; the photo leaves the card 133 px beside controls on its corner: too little.
	const tools = { x: 577, y: 13, w: 310, h: 50 };
	const portrait = desk({ ar: 3 / 4, width: 900, height: 700, tools });
	assert.equal(portrait.arrangement, "float");
	assert.equal(portrait.tools, null, "the controls stay at the screen's corner");
	assert.deepEqual(portrait.caption, { x: 223, y: 40, w: 223, anchor: "top" });
	assert.ok(portrait.caption.x + portrait.caption.w < tools.x, "the card ends before the controls start");

	// Larger controls at the screen's corner reach over the photo: the card narrows to stay clear of them...
	const tall = { ar: 3 / 4, width: 760, height: 800, frames: 373, limit: 0 };
	const narrowed = desk({ ...tall, tools: { x: 350, y: 20, w: 390, h: 75 } });
	assert.equal(narrowed.arrangement, "float");
	assert.deepEqual({ x: narrowed.caption.x, y: narrowed.caption.y, w: narrowed.caption.w }, { x: 118, y: 44, w: 220 });
	// ...and goes under them, with its Live icon, when narrowing would leave it under 200 px.
	const under = desk({ ...tall, tools: { x: 290, y: 20, w: 450, h: 75 }, badge: 28 });
	assert.deepEqual(under.badge, { x: 118, y: 107 }, "12 px under the controls");
	assert.deepEqual({ y: under.caption.y, w: under.caption.w }, { y: 143, w: 254 });
});

test("floating, the date card keeps clear of the strip's tray: wider beside the controls, then under them, then over a tray of frames alone", () => {
	// A phone on its side, 740 × 360: a portrait on top of a stack floats on a photo 240 px wide and 320 tall, the
	// controls over its top right. The tray is 92 px with the line of its label, 70 with its frames alone, and stands
	// on its bottom edge 22 px above the photo's: the card ends 8 px above it.
	const tools = { x: 417, y: 13, w: 310, h: 50 };
	const tray = { label: 92, bare: 70 };
	const at = (heights, badge = 0) => {
		const seen = [];
		const height = (w) => {
			seen.push(w);
			return heights(w);
		};
		const plan = desk({ ar: 3 / 4, width: 740, height: 360, frames: 8, tools, badge, card: { ...CARD, height }, strip: { h: 62, inCaption: true, tray } });
		return { plan, seen };
	};
	const { plan: roomy, seen } = at(() => 120);
	assert.equal(roomy.arrangement, "float");
	assert.deepEqual(roomy.photo, { x: 250, y: 20, w: 240, h: 320 });
	assert.deepEqual(roomy.caption, { x: 270, y: 40, w: 108, anchor: "top" }, "a card that fits keeps its share of the photo");
	assert.deepEqual(seen, [108], "measured at that width alone");
	assert.equal(roomy.strip.y, 318);
	assert.equal(roomy.strip.label, true);
	// A card taller at its share than the 178 px above the tray: as wide as the controls leave it, at the top.
	const lines = (w) => (w < 120 ? 230 : w < 150 ? 170 : 125);
	const beside = at(lines).plan;
	assert.deepEqual(beside.caption, { x: 270, y: 40, w: 135, anchor: "top" }, "12 px clear of the controls");
	assert.ok(beside.caption.y + 170 <= beside.strip.y - tray.label - 8);
	// With a Live icon above it, the card goes under the controls as wide as the photo, and its icon with it.
	const live = at(lines, 28).plan;
	assert.deepEqual(live.badge, { x: 270, y: 75 });
	assert.deepEqual(live.caption, { x: 270, y: 111, w: 200, anchor: "top" });
	assert.equal(live.tools, null, "the controls keep their place");
	assert.ok(live.caption.y + 125 > live.strip.y - tray.label - 8, "even so too tall for a tray with its label...");
	assert.equal(live.strip.label, false, "...so the tray keeps its frames alone");
	assert.ok(live.caption.y + 125 <= live.strip.y - tray.bare - 8);
	// A card a little too tall for the room above a tray of frames alone comes right down to it, so the frames show.
	const close = at((w) => (w < 200 ? 300 : 133), 28).plan;
	assert.equal(close.strip?.label, false, "the tray keeps its frames alone");
	assert.ok(close.caption.y + 133 <= close.strip.y - tray.bare, "the card ends at the tray, not over it");
	// A card that fits over no tray at all: the tray does not show.
	const none = at(() => 300).plan;
	assert.equal(none.arrangement, "float");
	assert.equal(none.strip, null);
	assert.deepEqual(none.caption, { x: 270, y: 75, w: 200, anchor: "top" }, "the card takes the widest place it has");
});

test("floating without a stack, a date card too tall for the photo at its share grows wider and stays on the photo", () => {
	// A portrait with four named people at 740 × 360: its card at its share of the photo would run past the photo's foot.
	const tools = { x: 417, y: 13, w: 310, h: 50 };
	const height = (w) => (w < 120 ? 300 : w < 150 ? 250 : 200);
	const plan = desk({ ar: 3 / 4, width: 740, height: 360, limit: 0, tools, card: { ...CARD, height } });
	assert.equal(plan.arrangement, "float");
	assert.equal(plan.strip, null);
	assert.equal(plan.caption.w, 135, "as wide as the controls leave it");
	assert.ok(plan.caption.y + 250 <= plan.photo.y + plan.photo.h, "the card ends on the photo");
});

test("on a phone a floating date card may be as wide as the photo, less its insets", () => {
	const plan = planStage({
		width: 375,
		height: 667,
		ar: 3 / 4,
		caption: { besideW: 320, belowH: 150, belowW: 335 },
		strip: { h: 0, inCaption: false },
		insets: { gutter: 12, top: 64, bottom: 96, gap: 16, edge: 80 },
		beside: false,
		card: { share: 1, min: 0 },
	});
	assert.equal(plan.arrangement, "float", "a caption under it would cost the photo about 47%");
	assert.deepEqual(plan.photo, { x: 12, y: 100, w: 351, h: 468 });
	assert.deepEqual(plan.caption, { x: 32, y: 120, w: 311, anchor: "top" });
	assert.equal(CARD.share, 0.45, "on a larger screen the card is at most 45% of the photo");
});

test("the limit is on the area: a caption costing 29% of the area keeps its place, one costing 31% floats", () => {
	const base = { ar: 16 / 9 };
	const loss = desk(base).loss;
	assert.equal(desk({ ...base, limit: loss + 0.01 }).arrangement, "below");
	assert.equal(desk({ ...base, limit: loss - 0.01 }).arrangement, "float");
	assert.equal(LIMIT, 0.3);
});

test("beside wins only when it keeps the photo more than 3% larger than below", () => {
	const at = (ar, tie) => desk({ ar, place: false, tie, limit: Infinity });
	const gain = (ar) => areaOf(at(ar, 0).photo) / areaOf(at(ar, Infinity).photo);
	// A photo of shape 1.27 is about 1.4% larger beside: the caption stays below. At 1.26 it is 3.1% larger: beside.
	assert.ok(gain(1.27) > 1 && gain(1.27) < 1.03);
	assert.equal(at(1.27).arrangement, "below");
	assert.ok(gain(1.26) > 1.03);
	assert.equal(at(1.26).arrangement, "beside");
});

test("a taller caption moves a photo's caption from beside to below, or onto the photo", () => {
	assert.equal(desk({ ar: 0.75 }).arrangement, "beside");
	const tall = planStage({ width: 1440, height: 900, ar: 0.75, caption: { besideW: 320, belowH: 104, besideH: 900 }, strip: { h: 0, inCaption: false }, insets: INSETS });
	assert.notEqual(tall.arrangement, "beside", "a caption taller than the photo cannot stand beside it");
	const wide = planStage({ width: 1440, height: 900, ar: 0.75, caption: { besideW: 700, belowH: 104 }, strip: { h: 0, inCaption: false }, insets: INSETS });
	assert.notEqual(wide.arrangement, "beside", "a wide caption leaves too little room beside");
});

test("the photo never leaves the screen or its area, whatever the shape and size", () => {
	for (const [width, height] of [[1440, 900], [1100, 700], [800, 1200], [2560, 1440]]) {
		for (const ar of [0.3, 0.5625, 0.75, 1, 4 / 3, 16 / 9, 3.3, 8]) {
			for (const frames of [0, 3, 40]) {
				const plan = desk({ ar, frames, width, height });
				assert.ok(inside(plan.photo, width, height), `${width}x${height} ar ${ar}`);
				if (plan.arrangement !== "float") {
					assert.ok(plan.photo.x >= INSETS.gutter && plan.photo.x + plan.photo.w <= width - INSETS.gutter, "inside the gutters");
					assert.ok(plan.photo.y >= INSETS.top && plan.photo.y + plan.photo.h <= height - INSETS.bottom, "between the top and the bottom");
				}
			}
		}
	}
});

test("a very small window never gets a negative size", () => {
	for (const [width, height] of [[320, 480], [200, 120], [0, 0]]) {
		const plan = desk({ ar: 4 / 3, frames: 5, width, height });
		for (const value of [plan.photo.w, plan.photo.h, plan.caption.w, plan.strip?.w ?? 0]) assert.ok(value >= 0, `${width}x${height}`);
	}
});

test("on a phone a 9:16 photo keeps its caption below, a full-width one, and loses about a fifth", () => {
	const plan = planStage({ width: 390, height: 844, ar: 9 / 16, caption: { besideW: 320, belowH: 100, belowW: 350 }, strip: { h: 0, inCaption: false }, insets: { gutter: 12, top: 64, bottom: 96, gap: 16, edge: 80 }, beside: false });
	assert.equal(plan.arrangement, "below");
	assert.ok(plan.loss > 0.18 && plan.loss < 0.26, `loss ${plan.loss}`);
	assert.deepEqual({ x: plan.caption.x, w: plan.caption.w }, { x: 20, w: 350 });
});

test("with the details open the photo fits the room they leave, its rows under it", () => {
	const area = { x: 84, y: 76, w: 1440 - 436 - 168, h: 900 - 76 - 24 };
	const plan = planDrawer({ ar: 4 / 3, area, rows: [66, 66] });
	assert.equal(plan.arrangement, "drawer");
	assert.deepEqual({ w: plan.photo.w, h: plan.photo.h }, { w: 836, h: 627 });
	assert.ok(plan.photo.x >= area.x && plan.photo.x + plan.photo.w <= area.x + area.w, "left of the details");
	assert.equal(plan.rows.length, 2);
	assert.ok(plan.rows[0].y >= plan.photo.y + plan.photo.h, "the film strip is under the photo");
	assert.equal(plan.rows[1].y, plan.rows[0].y + 66, "Looks like is under the film strip");
	assert.equal(plan.rows[1].y + 66, area.y + area.h, "the rows end at the foot of the room");
	const tall = planDrawer({ ar: 3 / 4, area, rows: [66, 66] });
	const bare = planDrawer({ ar: 3 / 4, area, rows: [] });
	assert.ok(bare.photo.h > tall.photo.h, "without rows the photo takes their room");
});

test("with the details open in a window too short for their rows, a row that would leave the photo under a third of its room does not show", () => {
	// A phone on its side, 667 × 375: its sheet leaves 116 px above it.
	const sheet = planDrawer({ ar: 3 / 4, area: { x: 12, y: 64, w: 643, h: 116 }, rows: [80, 56], least: 1 / 3 });
	assert.deepEqual(sheet.rows, [], "neither the film strip nor Looks like");
	assert.equal(sheet.photo.h, 116, "the photo has the room");
	// Room for one row: Looks like goes first, the film strip stays at the foot of the room.
	const one = planDrawer({ ar: 3 / 4, area: { x: 12, y: 64, w: 643, h: 220 }, rows: [80, 56], least: 1 / 3 });
	assert.equal(one.rows.length, 1);
	assert.equal(one.rows[0].y + 80, 64 + 220);
	// 844 × 390 beside the drawer: both rows leave the photo 136 of 290 px, and both show.
	assert.equal(planDrawer({ ar: 3 / 4, area: { x: 84, y: 76, w: 240, h: 290 }, rows: [70, 66], least: 1 / 3 }).rows.length, 2);
	assert.equal(planDrawer({ ar: 3 / 4, area: { x: 12, y: 64, w: 643, h: 116 }, rows: [80, 56] }).rows.length, 2, "without a least share every row shows");
});

// The rooms the stage gives the photo with the details open: beside a drawer 412 px wide (25.75rem at a text size of
// 16 px; 436 px with its margins), the film strip and Looks like 66 px each under the photo; or above a sheet from the
// middle of the screen, as on a phone, the film strip 80 px with its label under it and Looks like 56 px.
const rooms = ({ width, height, aside = 412, frames = true, similar = true }) => ({
	drawer: { area: { x: 84, y: 76, w: width - aside - 24 - 168, h: height - 100 }, rows: [frames && 66, similar && 66].filter(Boolean) },
	sheet: { area: { x: 12, y: 64, w: width - 24, h: Math.round(height / 2) - 72 }, rows: [frames && 80, similar && 56].filter(Boolean) },
});

test("with the details open, a desktop window gives every photo the drawer, a panorama too", () => {
	for (const [width, height] of [[1440, 900], [1920, 1080], [1024, 768]]) {
		for (const strips of [{ frames: false, similar: false }, { frames: false, similar: true }, { frames: true, similar: true }]) {
			assert.equal(detailsInSheet(rooms({ width, height, ...strips })), false, `${width}x${height} ${JSON.stringify(strips)}`);
		}
	}
	// A 2816 × 848 panorama without strips would be larger above a sheet than beside the drawer, at 1440 × 900 and at
	// 1920 × 1080. It opens its details in the drawer all the same, as the photos before and after it do.
	const panorama = 2816 / 848;
	for (const [width, height] of [[1440, 900], [1920, 1080]]) {
		const bare = rooms({ width, height, frames: false, similar: false });
		const on = (room) => areaOf(planDrawer({ ar: panorama, ...room }).photo);
		assert.ok(on(bare.sheet) > on(bare.drawer), `${width}x${height}`);
		assert.equal(detailsInSheet(bare), false);
	}
});

test("a window too narrow for the drawer, or one with a large text size, opens the details in a sheet", () => {
	assert.equal(detailsInSheet(rooms({ width: 760, height: 1000 })), true, "the drawer would leave the photo 156 px");
	// At a text size of 24 px the drawer is 618 px wide: 1440 × 900 keeps it; a narrow window does not.
	assert.equal(detailsInSheet(rooms({ width: 1440, height: 900, aside: 618 })), false);
	assert.equal(detailsInSheet(rooms({ width: 900, height: 900, aside: 618 })), true);
});

test("beside the photo the film strip takes up to two rows; a larger stack shows the frames that fit, each count of more in a frame's place", () => {
	assert.deepEqual(sideFilm(3, 320, 44), { frames: 3, rows: 1 });
	assert.deepEqual(sideFilm(8, 320, 44), { frames: 8, rows: 2 }, "six frames to a row of 320 px");
	assert.deepEqual(sideFilm(12, 320, 44), { frames: 12, rows: 2 });
	assert.deepEqual(sideFilm(93, 320, 44), { frames: 10, rows: 2 }, "ten frames and the counts before and after them");
	assert.deepEqual(sideFilm(93, 320, 48), { frames: 10, rows: 2 }, "frames for a finger, as many to a row");
	assert.deepEqual(sideFilm(93, 200, 44), { frames: 6, rows: 2 }, "a narrower caption, four to a row");
});

test("the film strip draws as many frames as fit beside its label", () => {
	assert.equal(framesThatFit(1067, 220, 44), 15);
	assert.equal(framesThatFit(836, 220, 44), 10);
	assert.equal(framesThatFit(100, 220, 44), 1, "always the photo shown");
	assert.ok(framesThatFit(1067, 220, 48) < framesThatFit(1067, 220, 44), "larger frames for a finger, fewer of them");
	// The tray of a Live Photo's stack of two at 844 × 390, its label under the frames: 185 px.
	assert.equal(framesThatFit(185, 0, 48), 1, "a stack larger than the line keeps the counts' room");
	assert.equal(framesThatFit(185, 0, 48, { of: 2 }), 2, "both frames of the stack fit without counts");
	assert.equal(framesThatFit(185, 0, 48, { of: 4 }), 1);
	assert.equal(framesThatFit(400, 220, 48, { of: 2 }), 2, "beside a label too, a stack that fits needs no counts");
	assert.equal(framesThatFit(400, 220, 48, { of: 8 }), 1, "beside a label the counts keep their room when the stack does not fit");
});

test("the film strip's label goes beside its frames only while a frame and the counts still fit beside it", () => {
	// The tray on a portrait at 900 × 700: 371 px inside, the label of a frame that is not on top 376 px wide.
	assert.equal(labelBeside(371, 376, 40), false, "the label goes under the frames");
	assert.equal(labelBeside(371, 290, 40), false, "and so does the shorter label of the photo on top");
	assert.equal(labelBeside(927, 376, 40), true, "a tray as wide as a large photo has the label beside");
	assert.equal(labelBeside(220 + 90 + 44, 220, 40), true, "one frame and the counts are enough");
	assert.equal(framesThatFit(371, 0, 40), 6, "with the label under them, six frames and the counts fit");
	// A tray 460 px inside with the label of a stack of eight, 300 px wide: one frame beside it, all eight under it.
	assert.equal(labelBeside(460, 300, 44, { of: 8 }), false, "the label goes under the frames when more of them show there");
	assert.equal(labelBeside(460, 150, 44, { of: 2 }), true, "a stack of two that fits beside the label keeps it there");
	assert.equal(labelBeside(927, 376, 40, { of: 11 }), true, "eleven frames fit beside a long label in a wide tray");
});

test("a Live Photo's clip is drawn in the photo's frame, turned with the photo", () => {
	assert.deepEqual(clipBox(0, 0.5625), { width: "100%", height: "100%", transform: "translate(-50%, -50%)" });
	// Turned once, the frame is 16:9 and the clip's box is the unturned 9:16, turned a quarter to the right.
	assert.deepEqual(clipBox(1, 16 / 9), { width: "56.2500%", height: "177.7778%", transform: "translate(-50%, -50%) rotate(90deg)" });
	assert.deepEqual(clipBox(2, 0.75), { width: "100%", height: "100%", transform: "translate(-50%, -50%) rotate(180deg)" });
	assert.equal(clipBox(-1, 16 / 9).transform, "translate(-50%, -50%) rotate(270deg)", "a turn to the left is three to the right");
});
