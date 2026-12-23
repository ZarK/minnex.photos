import assert from "node:assert/strict";
import test from "node:test";

import { createDimensionStore } from "../../apps/web/src/filters/dimension-store.mjs";
import { createPictures } from "../../apps/web/src/filters/pictures.mjs";
import { createPersonCards } from "../../apps/web/src/engine/person-cards.mjs";

const DIMENSIONS = [
	{ key: "place", label: "Places", position: 2 },
	{ key: "date", label: "Dates", position: 1 },
	{ key: "ai", label: "Tags", position: 3 },
];

const withNodes = (key) => ({ ...DIMENSIONS.find((dim) => dim.key === key), nodes: [{ id: `${key}:a`, label: "A", parentId: null }] });

function fakeRead() {
	const asked = [];
	const read = async (keys, { nodes }) => {
		asked.push({ keys, nodes });
		return { dimensions: DIMENSIONS.map((dim) => (nodes && keys.includes(dim.key) ? withNodes(dim.key) : dim)) };
	};
	return { asked, read };
}

test("the list of dimensions is asked for without their values, in the engine's order", async () => {
	const { read, asked } = fakeRead();
	const store = createDimensionStore(read);
	const list = await store.list();
	assert.deepEqual(list.map((dim) => dim.key), ["date", "place", "ai"]);
	assert.deepEqual(asked, [{ keys: ["date"], nodes: false }]);
	assert.equal(store.trees.size, 0);
});

test("a tree is read when a section needs it, once, and not again", async () => {
	const { read, asked } = fakeRead();
	const store = createDimensionStore(read);
	await store.list();
	await store.ensure(["place"]);
	await store.ensure(["place"]);
	assert.deepEqual(asked.slice(1), [{ keys: ["place"], nodes: true }]);
	assert.ok(store.trees.get("place").nodes.has("place:a"));
	assert.equal(store.trees.has("ai"), false, "the sections nobody opened read nothing");
});

test("sections asked for while their trees are on the way share the request", async () => {
	const { read, asked } = fakeRead();
	const store = createDimensionStore(read);
	await Promise.all([store.ensure(["place", "ai"]), store.ensure(["place"]), store.ensure(["ai"])]);
	assert.equal(asked.length, 1);
	assert.deepEqual(asked[0].keys, ["place", "ai"]);
});

test("an engine that sends the values with the list has them kept", async () => {
	const store = createDimensionStore(async () => ({ dimensions: [withNodes("date"), DIMENSIONS[0]] }));
	await store.list();
	assert.ok(store.trees.has("date"));
	assert.equal(store.trees.has("place"), false);
});

test("a tree that failed to load is asked for again", async () => {
	let fail = true;
	const store = createDimensionStore(async (keys) => {
		if (fail) throw new Error("engine away");
		return { dimensions: [withNodes(keys[0])] };
	});
	await assert.rejects(store.ensure(["place"]), /engine away/);
	fail = false;
	await store.ensure(["place"]);
	assert.ok(store.trees.has("place"));
});

test("the faces of rows that come into view together are read in one request", async () => {
	const posted = [];
	const client = {
		post: async (path, body) => {
			posted.push([path, body.personIds]);
			return { people: body.personIds.map((id) => ({ id, name: id, portrait: id === "p3" ? null : { faceId: `f-${id}` } })) };
		},
	};
	const pictures = createPictures({ client, personCards: createPersonCards(client, { waitMs: 5 }) });
	await Promise.all(["p1", "p2", "p3", "p1"].map((id) => pictures.loadFace(id)));
	assert.equal(posted.length, 1);
	assert.deepEqual(posted[0][1], ["p1", "p2", "p3"]);
	assert.match(pictures.face("p1"), /\/faces\/f-p1\/crop/);
	assert.equal(pictures.face("p3"), null);
	assert.equal(pictures.face("p9"), undefined);
});

test("a person whose portrait is a photo, not a face, shows that photo", async () => {
	const client = { post: async (path, body) => ({ people: body.personIds.map((id) => ({ id, name: id, portrait: { minnexItemId: `m-${id}` } })) }) };
	const items = { thumbnailUrl: (id, size) => `/thumb/${id}/${size}` };
	const pictures = createPictures({ client, items, personCards: createPersonCards(client, { waitMs: 5 }) });
	await pictures.loadFace("p1");
	assert.equal(pictures.face("p1"), "/thumb/m-p1/medium");
});

test("a tree whose stamp the engine moved (a pet renamed) stays clickable while marked stale and refreshes on ensure", async () => {
	let stamps = { pet: 4, place: 9 };
	let label = "Rexy4";
	let failNodes = false;
	const asked = [];
	const read = async (keys, { nodes }) => {
		asked.push({ keys, nodes });
		if (nodes && failNodes) throw new DOMException("Aborted", "AbortError");
		return {
			dimensions: ["pet", "place"].map((key, index) => ({
				key, label: key, position: index + 1, treeStamp: stamps[key],
				...(nodes && keys.includes(key) ? { nodes: [{ id: `${key}:a`, label: key === "pet" ? label : "Oslo", parentId: null }] } : {}),
			})),
		};
	};
	const store = createDimensionStore(read);
	await store.ensure(["pet", "place"]);
	const first = await store.sync(["pet", "place"]);
	assert.deepEqual(first.dropped, [], "Nothing moved: every tree is kept.");
	assert.deepEqual(first.list.map((dim) => dim.key), ["pet", "place"], "The sorted list comes back from the same read.");
	stamps = { pet: 5, place: 9 };
	label = "Rexy5";
	const second = await store.sync(["pet", "place", "ai"]);
	assert.deepEqual(second.dropped, ["pet"], "Only the tree that moved is marked stale; one never read is not asked about.");
	assert.deepEqual(second.list.map((dim) => dim.key), ["pet", "place"]);
	assert.equal(store.trees.has("pet"), true, "Previous tree stays clickable while stale until background refresh lands.");
	assert.equal(store.trees.get("pet").nodes.get("pet:a").label, "Rexy4");
	assert.equal(store.trees.has("place"), true);

	// Aborted/failed background refresh preserves the existing tree so user clicks never drop.
	failNodes = true;
	await assert.rejects(() => store.ensure(["pet"]), { name: "AbortError" });
	assert.equal(store.trees.get("pet").nodes.get("pet:a").label, "Rexy4");

	// Once refresh succeeds, the stale tree is atomically replaced.
	failNodes = false;
	await store.ensure(["pet"]);
	assert.equal(store.trees.get("pet").nodes.get("pet:a").label, "Rexy5");
	assert.deepEqual(asked.at(-3), { keys: ["date"], nodes: false }, "The stamps come from the small list of dimensions.");
});
