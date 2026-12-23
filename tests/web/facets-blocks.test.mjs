import assert from "node:assert/strict";
import test from "node:test";

import { captureBlock, colorsBlock, detailsBlock, eventsBlock, peopleBlock, placesBlock, seenBlock, sourcesBlock, weatherBlock, whenBlock, wheelSvg } from "../../apps/web/src/facets/facet-blocks.mjs";

const pictures = { portrait: () => null, cover: () => null };

test("names from the engine are escaped wherever they are drawn", () => {
	const evil = '<img src=x onerror="alert(1)">';
	const html = [
		peopleBlock({ values: [{ id: "person:a", label: evil, n: 3 }], more: false }, pictures),
		eventsBlock({ values: [{ id: "trip:t", label: evil, n: 3 }], more: false }, pictures),
		seenBlock([{ id: "ai:x", label: evil, n: 3 }]),
		captureBlock([{ dimension: "capture", id: "capture:mode:live", glyph: "live", short: evil, n: 3, all: false }]),
	].join("");
	assert.ok(!html.includes("<img src=x"), html);
	assert.ok(html.includes("&lt;img src=x"));
});

test("a value that holds every photo is drawn disabled with its tooltip and no way to choose it", () => {
	const html = detailsBlock([{ dimension: "detail", id: "detail:burst", glyph: "burst", short: "Bursts", n: 58, all: true }, { dimension: "file", id: "file:shape:portrait", glyph: "portrait", short: "Portrait", n: 3, all: false }]);
	const [burst, portrait] = html.split("<button").slice(1);
	assert.match(burst, /aria-disabled="true"/);
	assert.match(burst, /data-tip="All 58 are bursts"/);
	assert.ok(!burst.includes("data-facet"));
	assert.match(portrait, /data-facet="file\|file:shape:portrait"/);
});

test("the Places block is omitted when nothing has a position, and shows See all only when there is more than one place", () => {
	assert.equal(placesBlock({ unplaced: 0, more: false }, { located: 0 }), "");
	assert.equal(placesBlock({ unplaced: 5, unplacedId: "place:none", more: false }, { located: 0 }), "");
	const map = placesBlock({ unplaced: 12, unplacedId: "place:none", more: true }, { located: 40 });
	assert.match(map, /data-see-all="place"/);
	assert.match(map, /data-larger-map/);
	assert.match(map, /12 unplaced/);
	assert.ok(!placesBlock({ unplaced: 0, more: false }, { located: 40 }).includes("data-see-all"));
});

test("the hue wheel has a button for each segment with photos, and an empty segment cannot be chosen", () => {
	const wheel = [
		{ id: "hue:3", index: 3, n: 40, swatch: "#83715b", name: "Hue 30–40°", neutral: false },
		{ id: "hue:20", index: 20, n: 10, swatch: "#4488aa", name: "Hue 200–210°", neutral: false },
		{ id: "hue:white", index: 0, n: 5, swatch: "#f0f0f0", name: "White", neutral: true },
	];
	const svg = wheelSvg(wheel);
	assert.equal((svg.match(/data-facet=/g) ?? []).length, 3);
	assert.equal((svg.match(/class="empty"/g) ?? []).length, 34);
	assert.match(svg, /<circle[^>]*data-facet="hue\|hue:white"/, "a single neutral is a full disc");
	assert.match(svg, /aria-label="Hue 30–40°, 40 photos"/);
});

test("weather shows the strip and range parts only when the model has them", () => {
	const tiles = [{ name: "rain", id: "weather:conditions:rain", n: 5, label: "Rain", all: false }];
	assert.ok(!weatherBlock({ tiles, strip: null, without: null }).includes("tstrip"));
	const bands = [{ name: "cold", id: "weather:temperature:cold", n: 10, label: "Cold", active: true }, { name: "warm", id: "weather:temperature:warm", n: 30, label: "Warm", active: false }];
	const html = weatherBlock({ tiles, strip: bands, without: { id: "weather:data:none", n: 7 } });
	assert.match(html, /tstrip/);
	assert.match(html, /7 without/);
	assert.match(html, /class="tb warm"[^>]*disabled/);
});

test("the histogram labels about seven buckets and disables an empty one", () => {
	const buckets = Array.from({ length: 14 }, (_, i) => ({ id: `date:${2000 + i}`, n: i === 5 ? 0 : 10 + i, short: `’${String(i).padStart(2, "0")}`, name: String(2000 + i) }));
	const html = whenBlock({ buckets });
	assert.equal((html.match(/<span>[^<]+<\/span>/g) ?? []).length, 7);
	assert.match(html, /class="hb zero"[^>]*disabled/);
});

test("the colour swatches and sources bar draw from the model", () => {
	const colors = { wheel: [{ id: "hue:1", index: 1, n: 3, swatch: "#aa5500", name: "Hue 10–20°", neutral: false }], swatches: [{ id: "color:red", label: "Red", swatch: "#6f413d", n: 3 }], depth: "shade", coloured: 3 };
	assert.match(colorsBlock(colors), /data-facet="color\|color:red"/);
	const sources = { path: ["Phones"], devices: true, segs: [{ id: "source:phone:A", n: 9, label: "A", kind: "phone", all: true }], below: [] };
	const html = sourcesBlock(sources);
	assert.match(html, /Sources<span class="fbpath">Phones<\/span>/);
	assert.match(html, /data-tip="All 9 are from A"/);
});
