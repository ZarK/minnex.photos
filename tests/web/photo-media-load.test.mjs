import assert from "node:assert/strict";
import test from "node:test";

import {
	armClip,
	createDisplayAhead,
	createDisplayLoad,
	createStepWait,
	DISPLAY_SETTLE_MS,
	dropClip,
	isNotConnectedError,
	offlineActionMessage,
	offlineVideoMessage,
	probeMediaError,
	readyPicture,
	shownFolderName,
	STEP_WAIT_MS,
	wakeClip,
} from "../../apps/web/src/photo/media-load.mjs";

function imageFactory() {
	const made = [];
	return {
		made,
		makeImage: () => {
			const image = { src: "", onload: null, onerror: null };
			made.push(image);
			return image;
		},
	};
}

test("a display picture starts only after the view rests on the photo, and not at all when it moves on", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const { made, makeImage } = imageFactory();
	const load = createDisplayLoad({ makeImage });
	const loaded = [];
	const how = (name) => ({ delayMs: DISPLAY_SETTLE_MS, onload: () => loaded.push(name), onerror() {} });
	load.start("/display/a", how("a"));
	t.mock.timers.tick(DISPLAY_SETTLE_MS - 1);
	load.start("/display/b", how("b"));
	t.mock.timers.tick(DISPLAY_SETTLE_MS - 1);
	load.start("/display/c", how("c"));
	assert.equal(made.length, 0, "an arrow key held down starts no download");
	t.mock.timers.tick(DISPLAY_SETTLE_MS);
	assert.equal(made.length, 1);
	assert.equal(made[0].src, "/display/c");
	made[0].onload();
	assert.deepEqual(loaded, ["c"]);
});

test("a display picture that is loading stops when another starts or the view closes, and its answer is not used", () => {
	const { made, makeImage } = imageFactory();
	const load = createDisplayLoad({ makeImage });
	const loaded = [];
	load.start("/display/a", { onload: () => loaded.push("a"), onerror() {} });
	const first = made[0];
	assert.equal(first.src, "/display/a", "a picture fetched ahead starts at once");
	load.start("/display/b", { onload: () => loaded.push("b"), onerror() {} });
	assert.equal(first.src, "", "the picture of the photo that was left stops downloading");
	assert.equal(first.onload, null);
	load.cancel();
	assert.equal(made[1].src, "", "closing stops the one that was loading");
	assert.equal(load.loading, false);
	assert.deepEqual(loaded, []);
});

test("a display picture that has loaded is let go of: starting the next one or closing never empties the one on the screen", () => {
	const { made, makeImage } = imageFactory();
	const load = createDisplayLoad({ makeImage });
	const shown = [];
	load.start("/display/a", { onload: (image) => shown.push(image), onerror() {} });
	made[0].onload();
	assert.equal(shown[0], made[0], "the loaded picture itself goes on the screen");
	assert.equal(load.loading, false);
	load.start("/display/b", { onload() {}, onerror() {} });
	load.cancel();
	assert.equal(made[0].src, "/display/a", "the picture on the screen keeps its address");
	assert.equal(made[1].src, "", "the one still loading stops");
});

/** A picture that decodes when told to, or fails to. */
function decodingImage() {
	let settle;
	const image = { src: "", decoding: "", decoded: false };
	image.decode = () => new Promise((resolve, reject) => {
		settle = (ok) => {
			image.decoded = ok;
			(ok ? resolve : reject)(new Error("broken"));
		};
	});
	return { image, settle: (ok) => settle(ok) };
}

test("a picture is readied before it shows: fetched from its address, or the one fetched ahead, and decoded", async () => {
	const fresh = decodingImage();
	const ready = readyPicture("/thumbnail/p?size=large&v=2", { makeImage: () => fresh.image });
	assert.equal(ready.img, fresh.image);
	assert.equal(ready.img.src, "/thumbnail/p?size=large&v=2");
	assert.equal(ready.img.decoding, "async");
	fresh.settle(true);
	assert.equal(await ready.decoded, true, "it can be drawn at once");

	const ahead = decodingImage();
	ahead.image.src = "/thumbnail/q?size=large&v=1";
	const adopted = readyPicture("/thumbnail/q?size=large&v=1", { image: ahead.image, makeImage: () => assert.fail("nothing is fetched again") });
	assert.equal(adopted.img, ahead.image, "the picture fetched ahead becomes the one shown");
	ahead.settle(false);
	assert.equal(await adopted.decoded, false, "a picture that cannot be decoded says so, and shows as it can");
});

test("the photo shown stays until the next one's picture is decoded, and at most a moment, counted from the first of quick steps", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	let clock = 1000;
	const wait = createStepWait({ now: () => clock });
	const settled = [];
	const tick = async (ms) => {
		clock += ms;
		t.mock.timers.tick(ms);
		for (let k = 0; k < 5; k++) await Promise.resolve();
	};

	// A picture fetched ahead decodes at once: the next photo shows as soon as it is ready.
	let decode;
	wait.until(new Promise((resolve) => { decode = resolve; })).then(() => settled.push("decoded"));
	await tick(30);
	decode(true);
	await tick(0);
	assert.deepEqual(settled, ["decoded"]);
	wait.shown();

	// An arrow key held: each step waits for a picture that is slow to come, and none waits longer than the first did.
	wait.until(new Promise(() => {})).then(() => settled.push("first"));
	await tick(150);
	wait.until(new Promise(() => {})).then(() => settled.push("second"));
	await tick(150);
	wait.until(new Promise(() => {})).then(() => settled.push("third"));
	await tick(STEP_WAIT_MS - 300 - 1);
	assert.deepEqual(settled, ["decoded"], "nothing changes on the screen before the wait is over");
	await tick(1);
	assert.deepEqual(settled, ["decoded", "first", "second", "third"], "the latest step shows, without its picture if need be");

	// Shown: the next step waits afresh.
	wait.shown();
	wait.until(new Promise(() => {})).then(() => settled.push("fresh"));
	await tick(STEP_WAIT_MS - 1);
	assert.equal(settled.includes("fresh"), false);
	await tick(1);
	assert.equal(settled.at(-1), "fresh");
});

test("a step never waits for the next photo's details beyond one frame after its picture is ready", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const frames = [];
	const wait = createStepWait({ now: () => 0, frame: (callback) => frames.push(callback) });
	const settled = [];
	const flush = async () => {
		for (let k = 0; k < 5; k++) await Promise.resolve();
	};

	// The details read ahead have answered: the photo shows as soon as its picture is decoded, no frame later.
	wait.until(Promise.resolve(true), Promise.resolve(true)).then(() => settled.push("read ahead"));
	await flush();
	assert.deepEqual(settled, ["read ahead"]);
	wait.shown();

	// A busy engine has not answered: the photo shows at the next frame, without waiting for the answer.
	let answer;
	wait.until(Promise.resolve(true), new Promise((resolve) => { answer = resolve; })).then(() => settled.push("next frame"));
	await flush();
	assert.deepEqual(settled, ["read ahead"], "the details have their one frame");
	assert.equal(frames.length > 0, true);
	for (const callback of frames.splice(0)) callback();
	await flush();
	assert.deepEqual(settled, ["read ahead", "next frame"]);
	answer(true);
	wait.shown();

	// An answer within that frame shows with the photo.
	wait.until(Promise.resolve(true), new Promise((resolve) => { answer = resolve; })).then(() => settled.push("answered in the frame"));
	await flush();
	answer(true);
	await flush();
	assert.equal(settled.at(-1), "answered in the frame");
});

function fakeClip() {
	const attributes = new Map();
	const clip = {
		preload: "auto",
		dataset: {},
		paused: false,
		loads: 0,
		pause() {
			clip.paused = true;
		},
		load() {
			clip.loads += 1;
		},
		removeAttribute(name) {
			attributes.delete(name);
		},
		get src() {
			return attributes.get("src") ?? "";
		},
		set src(value) {
			attributes.set("src", value);
		},
	};
	return clip;
}

test("a Live Photo's clip has no address to fetch until the pointer asks for it", () => {
	const clip = fakeClip();
	armClip(clip, "/clip/1");
	assert.equal(clip.preload, "none");
	assert.equal(clip.src, "", "opening the photo downloads nothing");
	wakeClip(clip);
	assert.equal(clip.src, "/clip/1");
	assert.equal(clip.preload, "auto");
	clip.src = "/clip/1?changed";
	wakeClip(clip);
	assert.equal(clip.src, "/clip/1?changed", "asking again does not start it again");
});

test("leaving the photo stops a clip that was downloading, and one that never started is left alone", () => {
	const woken = fakeClip();
	armClip(woken, "/clip/1");
	wakeClip(woken);
	dropClip(woken);
	assert.equal(woken.src, "");
	assert.equal(woken.loads, 1, "the player is told to let go of the file");
	assert.equal(woken.paused, true);
	const asleep = fakeClip();
	armClip(asleep, "/clip/2");
	dropClip(asleep);
	assert.equal(asleep.loads, 0);
});

test("stepping through several photos fetches no display picture ahead; resting fetches the next one's", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const { made, makeImage } = imageFactory();
	const ahead = createDisplayAhead({ makeImage });
	// An arrow key held: each step moves, shows a photo and plans the next, a moment apart that is shorter than the settle.
	for (const id of ["a", "b", "c", "d"]) {
		ahead.moved();
		ahead.rest({ keep: [id], next: { id: `${id}+`, url: `/display/${id}+` } });
		t.mock.timers.tick(DISPLAY_SETTLE_MS - 1);
	}
	assert.equal(made.length, 0, "no display address was requested while stepping");
	assert.equal(ahead.urlOf("d+"), undefined);
	t.mock.timers.tick(1);
	assert.deepEqual(made.map((image) => image.src), ["/display/d+"]);
	assert.equal(ahead.urlOf("d+"), "/display/d+", "the picture loads from the address that was fetched");
});

test("a display picture fetched ahead stops when its photo is neither the one shown nor the next", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const { made, makeImage } = imageFactory();
	const ahead = createDisplayAhead({ makeImage });
	ahead.rest({ keep: ["a"], next: { id: "b", url: "/display/b" } });
	t.mock.timers.tick(DISPLAY_SETTLE_MS);
	assert.equal(made[0].src, "/display/b");
	// Stepped to b: it stays while shown, and its fetch is kept.
	ahead.moved();
	ahead.rest({ keep: ["b"], next: { id: "c", url: "/display/c" } });
	assert.equal(made[0].src, "/display/b");
	t.mock.timers.tick(DISPLAY_SETTLE_MS);
	assert.equal(made[1].src, "/display/c");
	// Stepped to c: b is behind and stops, c stays while shown.
	ahead.moved();
	ahead.rest({ keep: ["c"], next: { id: "d", url: "/display/d" } });
	assert.equal(made[0].src, "", "the photo left behind stops downloading");
	assert.equal(ahead.urlOf("b"), undefined);
	assert.equal(made[1].src, "/display/c");
	ahead.clear();
	assert.equal(made[1].src, "");
});

test("offline media helpers format calm messages and probe structured content errors with Range bytes=0-0", async () => {
	assert.equal(isNotConnectedError({ code: "source_folder_not_connected" }), true);
	assert.equal(isNotConnectedError({ code: "original_missing" }), false);
	assert.equal(shownFolderName({ fileCopies: [{ isShown: false, sourceFolderName: "Other" }, { isShown: true, sourceFolderName: "Passport HD" }] }), "Passport HD");
	assert.equal(shownFolderName(null), "");
	assert.equal(offlineVideoMessage("Passport HD"), "Connect the drive (Passport HD) to play this video");
	assert.equal(offlineVideoMessage(""), "Connect the drive to play this video");
	assert.equal(offlineActionMessage("edit it", "Passport HD"), "Connect the drive holding this photo (Passport HD) to edit it.");
	assert.equal(offlineActionMessage("edit it", "", { kind: "video" }), "Connect the drive holding this video to edit it.");

	const seenHeaders = [];
	const offlineResult = await probeMediaError("/api/app/minnex-items/m1/content", {
		fetchImpl: async (_url, opts) => {
			seenHeaders.push(opts.headers);
			return {
				ok: false,
				status: 404,
				headers: new Headers({ "content-type": "application/json" }),
				json: async () => ({ error: { code: "source_folder_not_connected", message: "The source folder of this file is not connected." } }),
			};
		},
	});
	assert.deepEqual(seenHeaders, [{ Range: "bytes=0-0" }]);
	assert.deepEqual(offlineResult, { status: 404, code: "source_folder_not_connected", message: "The source folder of this file is not connected." });

	let cancelled = false;
	const okResult = await probeMediaError("/api/app/minnex-items/m1/content", {
		fetchImpl: async () => ({
			ok: true,
			status: 206,
			headers: new Headers({ "content-type": "video/mp4" }),
			body: { cancel: async () => { cancelled = true; } },
		}),
	});
	assert.equal(cancelled, true);
	assert.deepEqual(okResult, { status: 206, code: "", message: "" });
});
