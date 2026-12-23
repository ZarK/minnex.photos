import assert from "node:assert/strict";
import test from "node:test";

import { createTidyAny } from "../../apps/web/src/engine/tidy-any.mjs";
import { createTidy } from "../../apps/web/src/engine/tidy.mjs";

/** A client that answers from a table and remembers what it was asked. */
function fakeClient(answers = {}) {
	const calls = [];
	return {
		calls,
		get: async (path) => {
			calls.push(["GET", path]);
			if (answers[path] instanceof Error) throw answers[path];
			return answers[path] ?? {};
		},
		post: async (path, body) => {
			calls.push(["POST", path, body]);
			return answers[path] ?? { changeSetId: "cs1" };
		},
	};
}

test("the plan of chosen photos is asked for with their ids", async () => {
	const client = fakeClient({ "/tidy/place-plan": { momentKey: "picked" } });
	const answer = await createTidyAny(client).placePlan(["a", "b"]);
	assert.equal(answer.momentKey, "picked");
	assert.deepEqual(client.calls[0], ["POST", "/tidy/place-plan", { minnexItemIds: ["a", "b"] }]);
});

test("the dates of photos are read in one request, up to the limit, and a photo that cannot be read is left out", async () => {
	const client = fakeClient({
		"/tidy/capture-times": {
			times: [
				{ minnexItemId: "a", local: "2023-01-21T17:22:03", precision: "datetime" },
				{ minnexItemId: "c", local: null, precision: "unknown" },
			],
		},
	});
	const ids = Array.from({ length: 300 }, (_, i) => `p${i}`);
	const dates = await createTidyAny(client).dates(["a", "b", "c", "d", ...ids], { limit: 300 });
	assert.deepEqual([...dates], [["a", { local: "2023-01-21T17:22:03", precision: "datetime" }], ["c", { local: null, precision: "unknown" }]]);
	assert.equal(client.calls.length, 1, "one request for all the photos");
	assert.deepEqual(client.calls[0].slice(0, 2), ["POST", "/tidy/capture-times"]);
	assert.equal(client.calls[0][2].minnexItemIds.length, 300);
	assert.equal(client.calls[0][2].minnexItemIds.includes(ids[295]), true);
	assert.equal(client.calls[0][2].minnexItemIds.includes(ids[296]), false, "no more than the limit is asked for");
});

test("when the times cannot be read, no photo has a date", async () => {
	const client = fakeClient();
	client.post = async () => {
		throw new Error("down");
	};
	assert.equal((await createTidyAny(client).dates(["a"])).size, 0);
});

test("the exact times of many photos are read in requests of at most 2,000, and dates without a time are left out", async () => {
	const client = fakeClient();
	client.post = async (path, body) => {
		client.calls.push(["POST", path, body]);
		return { times: body.minnexItemIds.map((id, i) => ({ minnexItemId: id, local: i % 2 ? "2020-01-01" : "2020-01-01T10:00:00+01:00", precision: i % 2 ? "date" : "datetime" })) };
	};
	const ids = Array.from({ length: 2500 }, (_, i) => `p${i}`);
	const times = await createTidy(client).times(ids);
	assert.deepEqual(client.calls.map(([, path, body]) => [path, body.minnexItemIds.length]), [["/tidy/capture-times", 2000], ["/tidy/capture-times", 500]]);
	assert.equal(times.p0, "2020-01-01T10:00:00");
	assert.equal("p1" in times, false);
	assert.equal(Object.keys(times).length, 1250);
	assert.deepEqual(await createTidy(client).times([]), {});
	assert.equal(client.calls.length, 2, "no request without photos");
});

test("a stale list of the engine asks for another look, a current one does not", async () => {
	let asked = 0;
	let current = 0;
	const client = fakeClient({ "/tidy/needs?room=place&show=open&order=newest&offset=0&limit=10&from=all": { counts: {}, stale: true } });
	const tidy = createTidy(client, { onStale: () => asked++, onFresh: () => current++ });
	await tidy.needs("place");
	assert.equal(asked, 1);
	assert.equal(current, 0);
	await tidy.needs("time");
	assert.equal(asked, 1);
	assert.equal(current, 1, "a current answer says so");
});

test("a move is one command for all the photos, and is taken back by its change set", async () => {
	const client = fakeClient();
	const api = createTidyAny(client);
	const answered = await api.shiftTimes(["a", "b"], -90, "library_selection_bar");
	assert.deepEqual(client.calls[0], ["POST", "/intent/setCaptureTime", { targets: ["a", "b"], payload: { shiftMinutes: -90 }, surface: "library_selection_bar" }]);
	await api.undo(answered);
	assert.deepEqual(client.calls[1], ["POST", "/intent/undo", { payload: { changeSetId: "cs1" }, surface: "library_selection_bar" }]);
});

test("one time for each photo is one command each, in one group that one undo takes back", async () => {
	const client = fakeClient();
	const api = createTidyAny(client);
	const answered = await api.setTimes([{ id: "a", at: "2020-02-28T12:00:00" }, { id: "b", at: "2020-02-28T12:00:01" }], "photo_view");
	const writes = client.calls.filter(([, path]) => path === "/intent/setCaptureTime");
	assert.equal(writes.length, 2);
	assert.deepEqual(writes[1][2].targets, ["b"]);
	assert.deepEqual(writes[1][2].payload, { at: "2020-02-28T12:00:01" });
	assert.equal(writes[0][2].group, answered.group);
	await api.undo(answered);
	assert.deepEqual(client.calls.at(-1), ["POST", "/intent/undo", { payload: { group: answered.group }, surface: "photo_view" }]);
});

test("one date for all, and one rough date for all, are one command for all the photos", async () => {
	const client = fakeClient();
	const api = createTidyAny(client);
	await api.setDate(["a", "b"], "2020-02-28", "library_selection_bar");
	await api.setRoughDate(["a", "b"], { precision: "season", year: 1987, season: "summer" }, "library_selection_bar");
	assert.deepEqual(client.calls[0][2].payload, { date: "2020-02-28" });
	assert.deepEqual(client.calls[0][2].targets, ["a", "b"]);
	assert.deepEqual(client.calls[1][2].payload, { precision: "season", year: 1987, season: "summer" });
});
