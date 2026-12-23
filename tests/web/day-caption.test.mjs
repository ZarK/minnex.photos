import assert from "node:assert/strict";
import test from "node:test";

import { ageText, bitHtml, captionHtml, dayCaption, fillDayCaptions, inferredText, invalidateDayCaptions, isTimelineChange, mountDayCaptions, peopleText, withPlace } from "../../apps/web/src/ui/day-caption.mjs";

test("children get their age as newborn, months or years", () => {
	assert.equal(ageText("newborn"), " (newborn)");
	assert.equal(ageText("8 mo"), " (8 mo)");
	assert.equal(ageText("7"), " (7)");
	assert.equal(ageText(null), "");
	assert.equal(peopleText([{ firstName: "Anna", age: "7" }, { firstName: "Ben", age: "8 mo" }, { firstName: "Carl", age: null }]), "with Anna (7), Ben (8 mo), Carl");
	assert.equal(peopleText([]), "");
});

test("a trip day and a workout are buttons to their pages", () => {
	const trip = bitHtml({ kind: "trip_day", text: "Day 3 of Italy", target: { kind: "trip", id: "trip_1" } });
	assert.ok(trip.startsWith("<button") && trip.includes('data-cap="trip"') && trip.includes('data-id="trip_1"'));
	const run = bitHtml({ kind: "workout", text: "Run 10.2 km", target: { kind: "workout", id: "act_1" } });
	assert.ok(run.includes('data-cap="workout"') && run.includes("Run 10.2 km"));
	assert.ok(!bitHtml({ kind: "workout", text: "Run", target: null }).includes("<button"));
});

test("a place found from the photos around is dotted text that says where it came from", () => {
	const html = bitHtml({ kind: "where", text: "Bygdøy", target: null, inferredSource: "nearby" });
	assert.ok(html.includes("cap-inferred") && !html.includes("<button"));
	assert.ok(html.includes('title="From a photo with GPS taken minutes apart"'));
	assert.ok(html.includes("From a photo with GPS taken minutes apart</span>"), "screen readers hear the source too");
	assert.equal(inferredText("route"), "From the workout route at its time");
	assert.equal(inferredText("copy"), "From a copy of this photo with GPS");
	assert.equal(inferredText("visit"), "From where you were then (visit timeline)");
});

test("a place from a photo position is a button; a whose-place label is plain text", () => {
	const place = bitHtml({ kind: "where", text: "Frognerparken", target: { kind: "place", id: "place:city:oslo-1" }, inferredSource: null });
	assert.ok(place.includes('data-cap="place"') && place.includes('title="The photos taken here"'));
	const home = bitHtml({ kind: "where", text: "At home", target: null, inferredSource: null });
	assert.ok(!home.includes("<button") && !home.includes("cap-inferred"));
});

test("words from the engine are escaped", () => {
	assert.ok(!captionHtml({ bits: [{ kind: "event", text: "<b>x</b>" }] }).includes("<b>"));
	assert.ok(!bitHtml({ kind: "where", text: '"><img src=x>', target: { kind: "place", id: '"><i>' } }).includes("<img"));
	assert.ok(!bitHtml({ kind: "people", people: [{ firstName: "<u>Ann</u>", age: null }] }).includes("<u>"));
});

test("the caption keeps the engine order, puts a dot between the bits and leaves out empty ones", () => {
	const html = captionHtml({
		bits: [
			{ kind: "special_day", text: "Christmas Eve" },
			{ kind: "weather", condition: null, temperature: 4 },
			{ kind: "event", text: "" },
			{ kind: "people", people: [{ firstName: "Anna", age: "3" }] },
		],
	});
	assert.equal(html.match(/vg-sep/g).length, 2);
	assert.ok(html.indexOf("Christmas Eve") < html.indexOf("4°") && html.indexOf("4°") < html.indexOf("with Anna (3)"));
	assert.equal(captionHtml({ bits: [] }), "");
});

test("a place is added to the choices made and never doubled", () => {
	const current = { date: { selected: ["date:2024"], excluded: [] }, place: { selected: ["place:country:NO"], excluded: [] } };
	const added = withPlace(current, "place:city:x");
	assert.deepEqual(added.place.selected, ["place:country:NO", "place:city:x"]);
	assert.deepEqual(added.date, current.date);
	assert.equal(withPlace(added, "place:city:x").place.selected.length, 2);
	assert.deepEqual(withPlace({}, "abc").place.selected, ["place:abc"]);
});

test("pressing a caption button opens the trip or the workout, or narrows the Library to the place", () => {
	const calls = [];
	const context = {
		go: (path) => calls.push(["go", path]),
		showFilters: (selections) => calls.push(["filters", selections]),
		selections: () => ({ date: { selected: ["date:2024"], excluded: [] } }),
	};
	let handler = null;
	const root = { addEventListener: (_, fn) => { handler = fn; }, removeEventListener: () => { handler = null; } };
	const stop = mountDayCaptions(context, root);
	const press = (cap, id) => handler({ target: { closest: () => ({ dataset: { cap, id } }) }, preventDefault() {}, stopPropagation() {} });
	press("trip", "trip_1");
	press("workout", "act 1");
	press("place", "place:city:x");
	assert.deepEqual(calls[0], ["go", "/places/trips/trip_1"]);
	assert.deepEqual(calls[1], ["go", "/places/workouts/act%201"]);
	assert.deepEqual(calls[2][1].place.selected, ["place:city:x"]);
	assert.deepEqual(calls[2][1].date.selected, ["date:2024"]);
	handler({ target: { closest: () => null } });
	assert.equal(calls.length, 3);
	stop();
	assert.equal(handler, null);
});

test("isTimelineChange matches timeline/reset causes and day/event/trip/home dimensions only", () => {
	assert.equal(isTimelineChange({ causes: ["timeline"] }), true);
	assert.equal(isTimelineChange({ causes: ["reset"] }), true);
	assert.equal(isTimelineChange({ causes: ["write"], dimensions: ["place", "home"] }), true);
	assert.equal(isTimelineChange({ causes: ["write"], dimensions: ["day"] }), true);
	assert.equal(isTimelineChange({ causes: ["write"], dimensions: ["event"] }), true);
	assert.equal(isTimelineChange({ causes: ["write"], dimensions: ["trip"] }), true);
	assert.equal(isTimelineChange({ causes: ["write"], dimensions: ["rating", "ai"] }), false);
	assert.equal(isTimelineChange({ causes: ["write"] }), false);
	assert.equal(isTimelineChange(null), false);
});

test("dayCaption caches reads, clears on timeline/home/people events, and resolves concurrent waiters across invalidation", async () => {
	const previousFetch = globalThis.fetch;
	let reads = 0;
	let whereText = "Nordfjord";
	globalThis.fetch = async (url) => {
		const path = String(url).replace("/api/app", "").split("?")[0];
		if (path === "/events") return new Promise(() => {});
		if (path === "/timeline/chapters") {
			reads += 1;
			return {
				ok: true,
				status: 200,
				headers: { get: () => "application/json" },
				json: async () => ({
					chapters: [{
						captions: [
							{ date: "2024-06-10", bits: [{ kind: "where", text: whereText }] },
							{ date: "2024-06-11", bits: [{ kind: "where", text: whereText }] },
						],
					}],
				}),
			};
		}
		throw new Error(`unexpected ${path}`);
	};
	const listeners = new Map();
	const events = {
		on(name, fn) {
			const set = listeners.get(name) ?? new Set();
			set.add(fn);
			listeners.set(name, set);
			return () => set.delete(fn);
		},
		emit(name, payload) {
			for (const fn of listeners.get(name) ?? []) fn(payload);
		},
	};
	const root = { addEventListener() {}, removeEventListener() {} };
	const stop = mountDayCaptions({ go() {}, showFilters() {}, events }, root);
	try {
		invalidateDayCaptions();
		const first = await dayCaption("2024-06-10");
		assert.match(first, /Nordfjord/);
		assert.equal(reads, 1);

		// Cached read without invalidation does not re-fetch.
		assert.equal(await dayCaption("2024-06-10"), first);
		assert.equal(reads, 1);

		// Unrelated dimension change does not clear the caption cache.
		whereText = "At Anna’s place";
		events.emit("library.changed", { causes: ["write"], dimensions: ["rating"] });
		assert.equal(await dayCaption("2024-06-10"), first);
		assert.equal(reads, 1);

		// Home dimension change clears the cache so the updated caption is fetched.
		events.emit("library.changed", { causes: ["write"], dimensions: ["place", "home"] });
		const updated = await dayCaption("2024-06-10");
		assert.match(updated, /At Anna’s place/);
		assert.equal(reads, 2);

		// people.changed also clears the cache.
		whereText = "At home";
		events.emit("people.changed", {});
		assert.match(await dayCaption("2024-06-10"), /At home/);
		assert.equal(reads, 3);

		// Concurrent callers across an invalidation both resolve cleanly instead of hanging.
		const p1 = dayCaption("2024-06-11");
		invalidateDayCaptions();
		const p2 = dayCaption("2024-06-11");
		const [r1, r2] = await Promise.all([p1, p2]);
		assert.match(r1, /At home/);
		assert.match(r2, /At home/);
	} finally {
		stop();
		invalidateDayCaptions();
		globalThis.fetch = previousFetch;
	}
});

test("fillDayCaptions discards stale in-flight captions after invalidation and paints the fresh generation", async () => {
	const previousFetch = globalThis.fetch;
	let releaseFirst = null;
	let calls = 0;
	globalThis.fetch = async (url) => {
		const path = String(url).replace("/api/app", "").split("?")[0];
		if (path === "/events") return new Promise(() => {});
		if (path === "/timeline/chapters") {
			calls += 1;
			if (calls === 1) {
				await new Promise((resolve) => { releaseFirst = resolve; });
				return {
					ok: true,
					status: 200,
					headers: { get: () => "application/json" },
					json: async () => ({ chapters: [{ captions: [{ date: "2024-06-12", bits: [{ kind: "where", text: "Stale Place" }] }] }] }),
				};
			}
			return {
				ok: true,
				status: 200,
				headers: { get: () => "application/json" },
				json: async () => ({ chapters: [{ captions: [{ date: "2024-06-12", bits: [{ kind: "where", text: "At Anna’s cabin" }] }] }] }),
			};
		}
		throw new Error(`unexpected ${path}`);
	};
	try {
		invalidateDayCaptions();
		const node = { dataset: { daycaption: "2024-06-12" }, isConnected: true, innerHTML: "" };
		const root = { querySelectorAll: () => [node] };
		fillDayCaptions(root);
		// Let the 10ms batch timer fire so call 1 is in-flight.
		await new Promise((resolve) => setTimeout(resolve, 25));
		assert.equal(calls, 1);
		// Invalidate while call 1 is still in-flight, then release call 1.
		invalidateDayCaptions();
		releaseFirst();
		await new Promise((resolve) => setTimeout(resolve, 40));
		assert.equal(calls, 2, "stale response triggers a fresh read for the connected node");
		assert.match(node.innerHTML, /At Anna’s cabin/, "fresh caption is painted rather than stale caption");
		assert.doesNotMatch(node.innerHTML, /Stale Place/);
	} finally {
		invalidateDayCaptions();
		globalThis.fetch = previousFetch;
	}
});
