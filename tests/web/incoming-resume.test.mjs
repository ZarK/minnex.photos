import assert from "node:assert/strict";
import test from "node:test";
import { DROP_GAP_LEAST_MS, DROP_GAP_MOST_MS, dropGap, leaveAt, MOST_SETTLED, settledArrivals, STREAM_MOST, STREAM_MS, takeArrivals } from "../../apps/web/src/incoming/model.mjs";

const arrivals = (...seqs) => seqs.map((seq) => ({ seq }));

test("takeArrivals animates only what is newer than the last one taken in", () => {
	const taken = takeArrivals(10, { newestSeq: 13, arrivals: arrivals(9, 10, 11, 12, 13) });
	assert.deepEqual(taken.news.map((photo) => photo.seq), [11, 12, 13]);
	assert.equal(taken.seq, 13);
});

test("takeArrivals never moves the number back and ignores a push it has seen", () => {
	const taken = takeArrivals(20, { newestSeq: 5, arrivals: arrivals(1, 2, 5) });
	assert.deepEqual(taken.news, []);
	assert.equal(taken.seq, 20);
	assert.deepEqual(takeArrivals(20, {}).news, []);
});

test("leaveAt goes on from before the oldest arrival still on its way", () => {
	assert.equal(leaveAt(40, [38, 35, 39]), 34);
	assert.equal(leaveAt(40, []), 40);
	assert.equal(leaveAt(40, new Set([50])), 40);
});

test("settledArrivals takes the gap up to the newest number and keeps the newest when there are many", () => {
	assert.deepEqual(settledArrivals(arrivals(3, 4, 5, 6, 7), 4, 6).map((photo) => photo.seq), [5, 6]);
	const many = arrivals(...Array.from({ length: MOST_SETTLED + 50 }, (_, index) => index + 1));
	const settled = settledArrivals(many, 0, many.length);
	assert.equal(settled.length, MOST_SETTLED);
	assert.equal(settled.at(-1).seq, many.length);
});

test("dropGap drops the photos waiting evenly over the stream's time, within its shortest and longest gap", () => {
	assert.equal(dropGap(8), STREAM_MS / 8);
	// A crowd drops as fast as it may; the last one or two slowly, until the next ones come.
	assert.equal(dropGap(STREAM_MOST * 3), DROP_GAP_LEAST_MS);
	assert.equal(dropGap(1), DROP_GAP_MOST_MS);
	assert.equal(dropGap(0), DROP_GAP_MOST_MS);
	// What may wait is what drops in the stream's time at the shortest gap.
	assert.ok(STREAM_MOST * DROP_GAP_LEAST_MS <= STREAM_MS);
});
