// The picture of the photo view: the large thumbnail, decoded before it goes on the screen, swapped for the display
// rendition once that has loaded and decoded, so the photo is never drawn half there; a video that plays whole; a Live
// Photo whose motion plays only while the pointer is on its Live icon, or a finger is held on the photo. The box is
// exactly the photo: the clip is drawn in the photo's own frame, and still and clip zoom together. A blurred photo or
// video shows and plays only when the user asks. Everything the engine cannot show says so in words.
import { engine } from "../engine/index.mjs";
import { esc } from "../ui/format.mjs";
import { GLYPHS } from "../ui/glyphs.mjs";
import { clipBox } from "./arrange.mjs";
import { videoEditStyle } from "./edit-model.mjs";
import { LIVE_MODES, liveStep } from "./live.mjs";
import { armClip, createDisplayLoad, DISPLAY_SETTLE_MS, dropClip, offlineVideoMessage, probeMediaError, readyPicture, shownFolderName, wakeClip } from "./media-load.mjs";

/** How long a finger rests on a Live Photo before its motion plays. */
const HOLD_MS = 350;
const NOTE_VIDEO = "This video format cannot be played here";
const NOTE_FILE = "This file cannot be shown here";

/**
 * The motion clip of a Live Photo among the file copies of its detail, when there is one that can be read.
 * @returns {string | null} the address of the clip's bytes
 */
export function liveClipUrl(detail) {
	const clip = (detail?.fileCopies ?? []).find((copy) => copy.captureRole === "motion_clip" && copy.state === "present" && !copy.setAside);
	return clip ? engine.items.fileCopyContentUrl(clip.fileCopyId) : null;
}

/**
 * @param {HTMLElement} pic  the picture area
 * @param {{ onShape: () => void }} hooks  `onShape`: the picture turned out to have another shape than its tile said
 * @returns the controls of the picture
 */
export function createPicture(pic, { onShape }) {
	const box = document.createElement("div");
	box.className = "picbox";
	pic.prepend(box);
	let state = null;
	let live = null;
	/** The edited version shown in the photo's place: { url, width, height, label? }, or null for the original. */
	let version = null;
	let generation = 0;
	let aspect = 1.5;
	/** The picture shown is older than the photo: its new thumbnail could not be read yet. */
	let stale = false;
	const displayLoad = createDisplayLoad();

	/** What zooms: the still, or the video, with the Live Photo's clip. */
	const target = () => box.querySelector(":scope > .pvphoto");
	const note = (text) => {
		const el = box.querySelector(".pv-picnote");
		if (el) {
			el.textContent = text;
			el.hidden = !text;
		}
	};
	const placeClip = () => {
		if (!live) return;
		const { width, height, transform } = clipBox(state?.quarterTurns ?? 0, aspect);
		Object.assign(live.clip.style, { width, height, transform });
	};
	const placeVideo = () => {
		if (!state?.video) return;
		const video = box.querySelector("video.vmain");
		if (!video) return;
		const liveRecipe = version?.liveRecipe ? version.recipe : null;
		const turns = version && !version.liveRecipe ? 0 : (state.quarterTurns ?? 0);
		const styled = videoEditStyle(liveRecipe, { aspect, quarterTurns: turns });
		video.classList.toggle("turned", styled.turned);
		video.style.width = styled.turned ? styled.width : "";
		video.style.height = styled.turned ? styled.height : "";
		video.style.transform = styled.transform;
		video.style.clipPath = styled.clipPath;
		video.style.filter = styled.filter;
	};
	const shape = (width, height) => {
		if (!(width > 0 && height > 0)) return;
		const next = width / height;
		if (Math.abs(next - aspect) / aspect < 0.002) return;
		aspect = next;
		placeClip();
		placeVideo();
		onShape();
	};

	/** The large thumbnail of the photo shown, readied to go on the screen. `image`: the one fetched ahead for it. */
	const ready = (id, version, image = null) => readyPicture(engine.items.thumbnailUrl(id, "large", version), { image });

	/**
	 * Shows `img`, the large thumbnail (decoded, or still on its way), as the photo, then the display picture in its place
	 * once that has loaded and decoded. `displayUrl` is the address the display picture was already fetched from ahead
	 * of time: it loads at once, from the cache. `settle` makes the display picture wait until the view has rested on
	 * the photo: it is for a photo stepped to.
	 */
	function loadImage(img, { displayUrl, settle = false } = {}) {
		const my = ++generation;
		displayLoad.cancel();
		const frame = box.querySelector(".pvphoto");
		if (!frame) return;
		const id = state.id;
		img.className = "vg-photo";
		img.alt = "";
		img.removeAttribute("style");
		const before = frame.querySelector(":scope > img");
		if (before !== img) {
			if (before) {
				before.onload = null;
				before.onerror = null;
				before.replaceWith(img);
			} else frame.prepend(img);
		}
		let shown = false;
		stale = false;
		const loaded = () => {
			if (my !== generation) return;
			shown = true;
			shape(img.naturalWidth, img.naturalHeight);
			box.querySelector(".pv-placeholder")?.setAttribute("hidden", "");
		};
		const failed = () => {
			if (my === generation && !shown) box.querySelector(".pv-placeholder")?.removeAttribute("hidden");
		};
		if (!img.complete) {
			img.onload = loaded;
			img.onerror = failed;
		} else if (img.naturalWidth > 0) loaded();
		else failed();
		// A photo the user has not asked to see is not fetched at full size.
		if (box.classList.contains("veiled")) return;
		// A photo only passed over, with an arrow key held, never fetches its display picture.
		loadDisplay(my, { url: displayUrl, delayMs: settle && !displayUrl ? DISPLAY_SETTLE_MS : 0 });
	}

	/**
	 * Fetches the display picture of the photo shown; once it has loaded and decoded, it takes the place of the picture
	 * on the screen, turned the way the user turned the photo, and the photo takes its shape in the same frame.
	 * `url`: the address it was fetched from ahead of time, when it was.
	 */
	function loadDisplay(my, { url, delayMs }) {
		const id = state.id;
		displayLoad.start(url ?? engine.items.displayUrl(id, state.version), {
			delayMs,
			onload: (display) => {
				// Decoded before it takes the place of what shows, so the photo never shows empty in between.
				display.decode().catch(() => undefined).then(() => {
					const shownNow = box.querySelector(".pvphoto > img");
					if (my !== generation || !shownNow) return;
					display.className = "vg-photo";
					display.alt = "";
					// The thumbnails are turned the way the user turned the photo; the display picture is the file as it
					// is, and is turned here.
					const sideways = state.quarterTurns % 2 !== 0;
					if (state.quarterTurns % 4 !== 0) {
						display.classList.add("turned");
						Object.assign(display.style, clipBox(state.quarterTurns, sideways ? display.naturalHeight / display.naturalWidth : display.naturalWidth / display.naturalHeight));
					}
					shownNow.onload = null;
					shownNow.onerror = null;
					shownNow.replaceWith(display);
					stale = false;
					shape(sideways ? display.naturalHeight : display.naturalWidth, sideways ? display.naturalWidth : display.naturalHeight);
					placeClip();
					box.querySelector(".pv-placeholder")?.setAttribute("hidden", "");
					note("");
				});
			},
			onerror: async () => {
				// Made for good never (422): the large thumbnail stays, with a note. For now (500), no note, and it is asked for again next time.
				const status = await engine.items.displayStatus(id);
				if (my !== generation) return;
				if (status === 422) note(NOTE_FILE);
			},
		});
	}

	/**
	 * Shows the edited version chosen in the photo's place, labelled, once it has loaded and decoded. A blurred photo
	 * does not fetch it until the user asks to see the photo. The version is the file as it is, already turned and cut, so
	 * it takes the photo's shape; the motion of a Live Photo does not fit it and is not offered.
	 */
	function applyVersion() {
		if (!version || !state || state.video || box.classList.contains("veiled")) return;
		const my = ++generation;
		displayLoad.cancel();
		const wanted = version;
		const img = new Image();
		img.className = "vg-photo";
		img.alt = "";
		img.src = wanted.url;
		img.decode().catch(() => undefined).then(() => {
			if (my !== generation || version !== wanted) return;
			if (!(img.naturalWidth > 0)) {
				note("This edited version cannot be shown here");
				return;
			}
			const frame = box.querySelector(".pvphoto");
			const before = frame?.querySelector(":scope > img");
			if (!frame) return;
			if (before) {
				before.onload = null;
				before.onerror = null;
				before.replaceWith(img);
			} else frame.prepend(img);
			stale = false;
			box.classList.add("edited");
			box.querySelector(".pv-edited")?.remove();
			box.insertAdjacentHTML("beforeend", `<div class="pv-edited${wanted.label ? " generated" : ""}"><span>${esc(wanted.label ?? "Edited")}</span><button type="button" data-version-original>Show original</button></div>`);
			shape(img.naturalWidth, img.naturalHeight);
			placeClip();
			box.querySelector(".pv-placeholder")?.setAttribute("hidden", "");
			note("");
		});
	}

	/** The photo's own picture is back, in its own shape. */
	function dropVersion() {
		box.classList.remove("edited");
		box.querySelector(".pv-edited")?.remove();
	}

	/**
	 * The pictures were made again (a turn, thumbnails that came late): the new thumbnail takes the old one's place once
	 * it is decoded, in the same frame as the photo's new shape. A new thumbnail that cannot be read yet never takes the
	 * place of the picture shown: that stays until the display picture, turned here, is decoded, and the thumbnail is
	 * asked for again when the engine tells of a change to the photo.
	 */
	function swapIn() {
		const my = ++generation;
		displayLoad.cancel();
		const next = ready(state.id, state.version);
		next.decoded.then((decoded) => {
			if (my !== generation) return;
			if (decoded) {
				loadImage(next.img);
				placeClip();
				if (version) applyVersion();
				return;
			}
			stale = true;
			if (version) applyVersion();
			else if (!box.classList.contains("veiled")) loadDisplay(my, { delayMs: 0 });
		});
	}

	function playVideo(video) {
		video.play?.().catch(() => {
			// The browser asked for a click first: the controls are there.
		});
	}

	function offlineLiveMessage(folderName = "") {
		const name = String(folderName ?? "").trim();
		return name ? `Connect the drive (${name}) to play this Live Photo` : "Connect the drive to play this Live Photo";
	}

	function prepareVideo(video, item) {
		const my = generation;
		video.addEventListener("loadedmetadata", () => {
			if (my !== generation) return;
			const sideways = !version && (state?.quarterTurns ?? 0) % 2 !== 0;
			shape(sideways ? video.videoHeight : video.videoWidth, sideways ? video.videoWidth : video.videoHeight);
			placeVideo();
		});
		video.addEventListener("error", async () => {
			if (my !== generation) return;
			const failedSrc = video.getAttribute("src") || video.src || "";
			// The player cannot play it: the poster stays, and says why.
			video.removeAttribute("controls");
			video.removeAttribute("src");
			video.load?.();
			const playingOriginal = !version?.url || version.liveRecipe;
			if (playingOriginal && state?.notConnected) {
				note(offlineVideoMessage(state.folderName));
				return;
			}
			if (playingOriginal && failedSrc) {
				const probed = await probeMediaError(failedSrc);
				if (my !== generation) return;
				if (probed.code === "source_folder_not_connected") {
					if (state) state.notConnected = true;
					note(offlineVideoMessage(state?.folderName));
					return;
				}
				if (probed.code === "original_missing") {
					note("Original video file is missing");
					return;
				}
			}
			note(NOTE_VIDEO);
		});
		if (!box.classList.contains("veiled")) {
			const playingOriginal = !version?.url || version.liveRecipe;
			if (playingOriginal && state?.notConnected) {
				placeVideo();
				note(offlineVideoMessage(state.folderName));
				return;
			}
			video.src = playingOriginal ? engine.items.contentUrl(item.id) : version.url;
			video.controls = true;
			placeVideo();
			if (item.autoplay) playVideo(video);
		}
	}

	function stopLoop(playing) {
		playing.clip.classList.remove("on");
		playing.button.classList.remove("playing");
		playing.clip.pause();
		playing.clip.muted = true;
		if (playing.clip.readyState > 0) playing.clip.currentTime = 0;
	}

	function startLoop(playing, sound) {
		playing.clip.muted = !sound;
		playing.clip.currentTime = 0;
		playing.clip.classList.add("on");
		playing.button.classList.add("playing");
		playing.clip.play().catch(() => stopLoop(playing));
	}

	/** The Live Photo's listeners go and its clip stops downloading. */
	function leaveLive() {
		if (!live) return;
		live.gone.abort();
		dropClip(live.clip);
	}

	function setupLive(url) {
		const photo = target();
		if (!url || live || !photo) return;
		const clip = document.createElement("video");
		clip.className = "vlive";
		clip.muted = true;
		clip.playsInline = true;
		// The clip downloads when the pointer first asks for it, not when the photo opens.
		armClip(clip, url);
		clip.setAttribute("aria-hidden", "true");
		const button = document.createElement("button");
		button.type = "button";
		button.className = "livebtn";
		button.setAttribute("aria-label", "Play Live Photo");
		button.dataset.tip = "Live Photo: hover to play, click for sound";
		button.innerHTML = `<span class="live-ring" aria-hidden="true"></span>${GLYPHS.live}<span>Live</span>`;
		// The clip is drawn in the photo's frame and zooms with it; the icon sits on the photo's corner.
		photo.append(clip);
		box.append(button);
		const gone = new AbortController();
		const { signal } = gone;
		live = { clip, button, mode: LIVE_MODES.still, gone };
		placeClip();
		let hold = 0;
		let holdAt = null;
		let clickedLive = false;
		const happen = (event) => {
			if (!live || live.clip !== clip || box.classList.contains("veiled")) return;
			if (event === "click") clickedLive = true;
			if (state?.notConnected) {
				if (event === "click") note(offlineLiveMessage(state.folderName));
				return;
			}
			const next = liveStep(live.mode, event);
			live.mode = next.mode;
			if (event === "enter" || event === "click") wakeClip(clip);
			if (next.act === "stop") stopLoop(live);
			else if (next.act) startLoop(live, next.act === "sound");
		};
		const letGo = () => {
			clearTimeout(hold);
			holdAt = null;
			happen("leave");
		};
		clip.addEventListener("ended", () => happen("ended"));
		clip.addEventListener("error", async () => {
			const my = generation;
			const failedUrl = clip.dataset.src || "";
			clip.classList.remove("on");
			if (clickedLive && failedUrl) {
				const probed = await probeMediaError(failedUrl);
				if (my !== generation) return;
				if (probed.code === "source_folder_not_connected") {
					if (state) state.notConnected = true;
					if (live) stopLoop(live);
					note(offlineLiveMessage(state?.folderName));
					return;
				}
			}
			button.remove();
			live = null;
		});
		// A mouse or pen plays it while on the Live icon; the photo itself plays nothing under the pointer.
		button.addEventListener("pointerenter", (e) => {
			if (e.pointerType !== "touch") happen("enter");
		}, { signal });
		button.addEventListener("pointerleave", (e) => {
			if (e.pointerType !== "touch") happen("leave");
		}, { signal });
		button.addEventListener("click", () => happen("click"), { signal });
		// A finger held on the photo plays it while held.
		box.addEventListener("pointerdown", (e) => {
			if (e.pointerType !== "touch" || e.target.closest(".livebtn, .veil-show")) return;
			holdAt = [e.clientX, e.clientY];
			hold = setTimeout(() => happen("enter"), HOLD_MS);
		}, { signal });
		box.addEventListener("pointermove", (e) => {
			if (e.pointerType === "touch" && holdAt && Math.hypot(e.clientX - holdAt[0], e.clientY - holdAt[1]) > 10) letGo();
		}, { signal });
		box.addEventListener("pointerup", (e) => e.pointerType === "touch" && letGo(), { signal });
		box.addEventListener("pointercancel", (e) => e.pointerType === "touch" && letGo(), { signal });
		// The finger held on the photo plays the clip, not the system's menu for a picture.
		box.addEventListener("contextmenu", (e) => {
			if (holdAt) e.preventDefault();
		}, { signal });
	}

	return {
		/**
		 * Readies the picture of a photo to show: its large thumbnail (a video's poster) fetched and decoded.
		 * `image`: the thumbnail fetched ahead for it, when there is one.
		 * @param {{ id: string, version?: string }} item
		 * @returns {{ img: object, decoded: Promise<boolean> }}
		 */
		ready: (item, image = null) => ready(item.id, item.version, image),
		/**
		 * Shows a photo: its picture at once from the large thumbnail, the one `readied` when it is given.
		 * @param {{ id: string, aspect: number, quarterTurns?: number, video: boolean, motion: boolean, color: string | null, version?: string, displayUrl?: string, settle?: boolean }} item
		 * @param {{ veiled: boolean, autoplay: boolean }} how
		 * @param {{ img: object } | null} [readied]
		 */
		show(item, { veiled, autoplay }, readied = null) {
			generation++;
			displayLoad.cancel();
			stale = false;
			state = { id: item.id, version: item.version, video: item.video, motion: item.motion, quarterTurns: item.quarterTurns ?? 0, autoplay, notConnected: item.notConnected === true, folderName: item.folderName ?? "" };
			version = null;
			leaveLive();
			live = null;
			aspect = item.aspect > 0 ? item.aspect : 1.5;
			box.className = `picbox${veiled ? " veiled" : ""}`;
			box.style.setProperty("--tile", item.color ?? "var(--bar)");
			box.innerHTML = '<div class="pvphoto">'
				+ (item.video ? `<video class="vmain" playsinline preload="metadata" poster="${esc(engine.items.thumbnailUrl(item.id, "large", item.version))}"></video>` : "")
				+ '</div><div class="pv-placeholder" hidden></div><p class="pv-picnote" role="status" hidden></p>'
				+ (veiled ? '<button type="button" class="veil-show" data-act="reveal">Reveal photo</button>' : "");
			if (item.video) prepareVideo(box.querySelector("video.vmain"), { ...item, autoplay });
			else loadImage(readied?.img ?? ready(item.id, item.version).img, { displayUrl: item.displayUrl, settle: item.settle === true });
		},
		/** The details arrived or changed: the format for a picture without thumbnails, the motion of a Live Photo, a video's address. */
		update(detail, { veiled }) {
			const format = String(detail?.capture?.format ?? detail?.listing?.fileFormat ?? "").toUpperCase();
			const placeholder = box.querySelector(".pv-placeholder");
			if (placeholder) placeholder.textContent = format;
			const folderName = shownFolderName(detail);
			if (state && folderName) {
				state.folderName = folderName;
				if (state.video && state.notConnected && !veiled && (!version?.url || version.liveRecipe)) {
					note(offlineVideoMessage(folderName));
				}
			}
			if (state?.motion && !state.video && !veiled) setupLive(liveClipUrl(detail));
		},
		/** An edited version takes the photo's or video's place (`{ url, width, height, recipe? }`), or the original comes back (null). */
		showVersion(next) {
			const before = version;
			version = next ?? null;
			if (!state) return;
			if (state.video) {
				const video = box.querySelector("video.vmain");
				if (version) {
					box.classList.add("edited");
					box.querySelector(".pv-edited")?.remove();
					box.insertAdjacentHTML("beforeend", `<div class="pv-edited${version.label ? " generated" : ""}"><span>${esc(version.label ?? "Edited")}</span><button type="button" data-version-original>Show original</button></div>`);
					if (video && !box.classList.contains("veiled") && version.url && !version.liveRecipe) {
						video.src = version.url;
						video.controls = true;
					}
					if (version.width > 0 && version.height > 0) shape(version.width, version.height);
					placeVideo();
					note("");
				} else if (before) {
					dropVersion();
					if (video && !box.classList.contains("veiled") && !before.liveRecipe) {
						if (state.notConnected) {
							video.removeAttribute("controls");
							video.removeAttribute("src");
							video.load?.();
							note(offlineVideoMessage(state.folderName));
						} else {
							video.src = engine.items.contentUrl(state.id);
							video.controls = true;
						}
					}
					placeVideo();
					onShape();
				}
				return;
			}
			if (version) applyVersion();
			else if (before) {
				dropVersion();
				if (!box.classList.contains("veiled")) swapIn();
			}
		},
		/** The edited version shown, or null. */
		get version() {
			return version;
		},
		/** The user asked to see it: the blur goes, media may play; a video plays at once when videos play as they show. */
		reveal(detail) {
			box.classList.remove("veiled");
			box.querySelector(".veil-show")?.remove();
			if (state?.video) {
				const video = box.querySelector("video.vmain");
				if (state.notConnected && (!version?.url || version.liveRecipe)) {
					note(offlineVideoMessage(state.folderName));
				} else if (video && !video.getAttribute("src")) {
					video.src = engine.items.contentUrl(state.id);
					video.controls = true;
					if (state.autoplay) playVideo(video);
				}
			} else {
				const img = box.querySelector(".pvphoto > img");
				if (img) loadImage(img);
				if (version) applyVersion();
				else if (state?.motion) setupLive(liveClipUrl(detail));
			}
		},
		/** The photo is blurred again ("Keep blurred"): nothing plays under the blur. */
		veil() {
			if (box.classList.contains("veiled")) return;
			box.classList.add("veiled");
			box.querySelector("video.vmain")?.pause?.();
			displayLoad.cancel();
			if (live) {
				stopLoop(live);
				leaveLive();
				live.clip.remove();
				live.button.remove();
				live = null;
			}
			box.insertAdjacentHTML("beforeend", '<button type="button" class="veil-show" data-act="reveal">Reveal photo</button>');
		},
		/**
		 * The photo or video was changed (turned, shown from another file): its new tile gives its turns, and its new picture
		 * shows, in its new shape, as soon as it is decoded.
		 */
		retile(tile) {
			if (!state) return;
			const prevTurns = state.quarterTurns ?? 0;
			state.quarterTurns = tile.quarterTurns ?? 0;
			state.version = tile.thumbnailVersion ?? String(Date.now());
			if (state.video) {
				const video = box.querySelector("video.vmain");
				if (video) {
					video.poster = engine.items.thumbnailUrl(state.id, "large", state.version);
				}
				if ((state.quarterTurns - prevTurns) % 2 !== 0 && aspect > 0) {
					aspect = 1 / aspect;
				}
				placeVideo();
				onShape();
				return;
			}
			swapIn();
		},
		/** The pictures were made again (thumbnails that came late). */
		reload(version = String(Date.now())) {
			if (!state) return;
			state.version = version;
			if (state.video) {
				const video = box.querySelector("video.vmain");
				if (video) video.poster = engine.items.thumbnailUrl(state.id, "large", state.version);
				return;
			}
			swapIn();
		},
		/** Whether the picture shown is older than the photo, and is to be read again when the engine tells of a change. */
		get stale() {
			return stale;
		},
		/** The shape of the picture, width over height: the tile's until the picture says otherwise. */
		get aspect() {
			return aspect;
		},
		get element() {
			return target();
		},
		/** The box of the photo: the stage gives it the photo's place and size. */
		get box() {
			return box;
		},
		get pauseable() {
			return box.querySelector("video.vmain");
		},
		destroy() {
			generation++;
			displayLoad.cancel();
			leaveLive();
			box.querySelector("video")?.pause?.();
			box.remove();
		},
	};
}
