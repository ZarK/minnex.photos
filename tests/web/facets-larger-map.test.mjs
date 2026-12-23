import assert from "node:assert/strict";
import test from "node:test";

import { placesBlock } from "../../apps/web/src/facets/facet-blocks.mjs";
import { clusterBox } from "../../apps/web/src/facets/facet-map.mjs";

test("the box of a dot has room round its cluster and stays inside the world", () => {
	const box = clusterBox({ lat: 60, lon: 10, bounds: { south: 59.9, west: 10.1, north: 60.1, east: 10.3 } });
	assert.ok(Math.abs(box.south - 59.8995) < 1e-9 && Math.abs(box.east - 10.3005) < 1e-9);
	assert.deepEqual(clusterBox({ lat: 90, lon: -180 }, 1), { south: 89, west: -180, north: 90, east: -179 });
});

test("the Places heading holds only its title and links, and the unplaced count sits on the map's corner", () => {
	const places = { more: true, unplaced: 2248, unplacedId: "place:none" };
	const html = placesBlock(places, { located: 40 });
	const head = html.slice(html.indexOf('<div class="fbh">'), html.indexOf("</div>", html.indexOf('<div class="fbh">')));
	assert.match(head, /Places/);
	assert.match(head, /See all/);
	assert.match(head, /Larger map/);
	assert.doesNotMatch(head, /unplaced/);
	const box = html.slice(html.indexOf('class="fmapbox"'));
	assert.match(box, /data-fmap/);
	assert.match(box, /2,248 unplaced/);
});

test("with no photo placed, the Places block is omitted so other facets can use the space", () => {
	assert.equal(placesBlock({ more: false, unplaced: 5, unplacedId: "place:none" }, { located: 0 }), "");
	assert.equal(placesBlock(null, { located: 10 }), "");
	assert.equal(placesBlock({ more: false, unplaced: 0 }, null), "");
});
