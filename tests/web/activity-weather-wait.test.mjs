import assert from "node:assert/strict";
import test from "node:test";
import { nextReadIn, weatherWaitText } from "../../apps/web/src/activity/model.mjs";

test("photos waiting for their weather say when they get it", () => {
	const now = new Date("2026-10-02T10:00:00Z");
	assert.equal(weatherWaitText({ online: true, resting: false }, now), "Looking up weather now.");
	assert.match(weatherWaitText({ online: true, resting: true, restFor: "day", restEndsAt: "2026-10-03T00:00:00Z" }, now), /Daily weather lookup limit reached\. Remaining photos will resume (tomorrow )?after \d\d:\d\d\./);
	assert.match(weatherWaitText({ online: true, resting: true, restFor: "hour", restEndsAt: "2026-10-02T11:00:00Z" }, now), /Hourly weather lookup limit reached\. Remaining photos will resume at \d\d:\d\d\./);
	assert.match(weatherWaitText({ online: true, resting: true, restFor: "budget", restEndsAt: "2026-10-02T10:20:00Z" }, now), /in about 20 minutes \(at \d\d:\d\d\)\./);
	assert.equal(weatherWaitText({ online: false }, now), "Weather lookups resume when this computer is online.");
});

test("photos waiting for their weather do not keep the page at its busy tempo for hours", () => {
	const now = Date.parse("2026-10-02T10:00:00Z");
	const waiting = [{ kind: "waiting", waiting: 14663 }];
	const delay = nextReadIn(waiting, { online: true, resting: true, restFor: "day", restEndsAt: "2026-10-03T00:00:00Z" }, now);
	assert.ok(delay >= 20_000, `a day's rest is read at a quiet page's pace, not every 3 s: ${delay}`);
	assert.equal(nextReadIn(waiting, { online: true, resting: true, restFor: "hour", restEndsAt: "2026-10-02T10:00:09Z" }, now), 9000, "and when the rest ends, the next read is then");
});
