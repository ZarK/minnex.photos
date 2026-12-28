// What the picture of the photo view fetches, and when. A picture is decoded before it goes on the screen. The display
// picture of a photo loads only after the view has rested on it a moment, and stops when the view moves on; a Live
// Photo's motion clip downloads only when the pointer asks for it, and stops when its photo is left.

/** How long the view rests on a photo before its display picture is fetched. */
export const DISPLAY_SETTLE_MS = 200;
/** The longest the photo shown waits for the next one's picture to decode before the next one shows without it. */
export const STEP_WAIT_MS = 400;

/**
 * How long the photo shown stays when the view moves on: until the next one's picture is decoded, and at most
 * `waitMs` counted from the first of several quick steps, so an arrow key held down still shows a photo that often.
 * The next one's details, read ahead with its picture, are waited for at most one frame more: a busy engine never
 * holds the step, and the caption fills in where its room is kept.
 * @param {{ waitMs?: number, now?: () => number, frame?: (callback: () => void) => unknown }} [options]
 */
export function createStepWait({ waitMs = STEP_WAIT_MS, now = () => performance.now(), frame = (callback) => requestAnimationFrame(callback) } = {}) {
	let since = 0;
	return {
		/**
		 * Resolves when `decoded` does, or when the photo shown has waited long enough; then when `answered` does, or
		 * at the next frame, whichever comes first.
		 * @param {Promise<unknown>} decoded  the next photo's picture
		 * @param {Promise<unknown> | null} [answered]  the next photo's details
		 */
		async until(decoded, answered = null) {
			if (!since) since = now();
			let timer = 0;
			const late = new Promise((resolve) => {
				timer = setTimeout(resolve, Math.max(0, since + waitMs - now()));
			});
			await Promise.race([decoded, late]);
			clearTimeout(timer);
			if (answered) await Promise.race([answered, new Promise((resolve) => frame(resolve))]);
		},
		/** A photo shows: the next step waits afresh. */
		shown() {
			since = 0;
		},
	};
}

/**
 * A picture readied before it goes on the screen: fetched and decoded, so it is drawn whole in the first frame it is
 * there. `image` is the picture fetched ahead for it, when there is one; otherwise it is fetched from `url`.
 * @param {string} url
 * @param {{ image?: object | null, makeImage?: () => { src: string, decoding?: string, decode: () => Promise<void> } }} [options]
 * @returns {{ img: object, decoded: Promise<boolean> }}  `decoded`: whether it can be drawn at once, when it is known
 */
export function readyPicture(url, { image = null, makeImage = () => new Image() } = {}) {
	const img = image ?? makeImage();
	img.decoding = "async";
	if (!image) img.src = url;
	return { img, decoded: img.decode().then(() => true, () => false) };
}

/**
 * The one display picture that is loading. Starting another, or cancelling, ends the one before: its timer is gone
 * and its download is stopped, so holding an arrow key fetches only what is shown at rest. One that has loaded is let
 * go of: it may be on the screen now.
 * @param {{ makeImage?: () => { src: string, onload: Function | null, onerror: Function | null, decoding?: string } }} [options]
 */
export function createDisplayLoad({ makeImage = () => new Image() } = {}) {
	let image = null;
	let timer = 0;

	function cancel() {
		clearTimeout(timer);
		timer = 0;
		if (image) {
			image.onload = null;
			image.onerror = null;
			image.src = "";
			image = null;
		}
	}

	return {
		/**
		 * @param {string} url
		 * @param {{ onload: (image: object) => void, onerror: () => void, delayMs?: number }} how  `delayMs` 0 starts at once
		 */
		start(url, { onload, onerror, delayMs = 0 }) {
			cancel();
			const begin = () => {
				timer = 0;
				const loading = makeImage();
				loading.decoding = "async";
				loading.onload = () => {
					image = null;
					onload(loading);
				};
				loading.onerror = onerror;
				image = loading;
				loading.src = url;
			};
			if (delayMs > 0) timer = setTimeout(begin, delayMs);
			else begin();
		},
		cancel,
		get loading() {
			return image !== null || timer !== 0;
		},
	};
}

/**
 * The display pictures fetched ahead of the view. Only the next photo's, and only once the view has rested on the photo
 * shown: a press of an arrow key ends the wait, so holding it fetches no display picture of a photo passed over. What
 * was fetched for a photo that is no longer shown or next stops downloading.
 * @param {{ makeImage?: () => { src: string }, settleMs?: number }} [options]
 */
export function createDisplayAhead({ makeImage = () => new Image(), settleMs = DISPLAY_SETTLE_MS } = {}) {
	/** photo id -> { url, image } */
	const fetched = new Map();
	let timer = 0;

	function stop(id) {
		const entry = fetched.get(id);
		if (!entry) return;
		entry.image.src = "";
		fetched.delete(id);
	}

	function wait() {
		clearTimeout(timer);
		timer = 0;
	}

	return {
		/** The view moves: a fetch that has not started does not start. */
		moved: wait,
		/**
		 * The view shows a photo: what was fetched for any other than `keep` and `next` stops, and the display picture of
		 * `next` is fetched when the view has rested for the settle time.
		 * @param {{ keep: string[], next: { id: string, url: string } | null }} what
		 */
		rest({ keep, next }) {
			wait();
			for (const id of [...fetched.keys()]) if (!keep.includes(id) && id !== next?.id) stop(id);
			if (!next || fetched.has(next.id)) return;
			timer = setTimeout(() => {
				timer = 0;
				const image = makeImage();
				image.src = next.url;
				fetched.set(next.id, { url: next.url, image });
			}, settleMs);
		},
		/** The address a photo's display picture was fetched from, when it was. */
		urlOf: (id) => fetched.get(id)?.url,
		clear() {
			wait();
			for (const id of [...fetched.keys()]) stop(id);
		},
	};
}

/** A motion clip waiting for the pointer: it knows its address and fetches nothing. */
export function armClip(clip, url) {
	clip.preload = "none";
	clip.dataset.src = url;
}

/** The pointer asks for the motion: the clip starts to download, once. */
export function wakeClip(clip) {
	if (!clip.dataset.src || clip.dataset.woken === "1") return;
	clip.dataset.woken = "1";
	clip.preload = "auto";
	clip.src = clip.dataset.src;
}

/** The photo is left: a clip that was downloading stops. */
export function dropClip(clip) {
	clip.pause?.();
	if (clip.dataset.woken === "1") {
		delete clip.dataset.woken;
		clip.removeAttribute("src");
		clip.load?.();
	}
}

/** Whether an engine error indicates the drive holding the original file is not connected. */
export function isNotConnectedError(error) {
	return error?.code === "source_folder_not_connected";
}

/** The source folder or drive name of the shown file copy from a photo detail, when known. */
export function shownFolderName(detail) {
	const copies = detail?.fileCopies;
	if (!Array.isArray(copies) || copies.length === 0) return "";
	const shown = copies.find((copy) => copy?.isShown) ?? copies[0];
	return String(shown?.sourceFolderName ?? "").trim();
}

/**
 * Calm plain-language notice when an action needs a photo or video whose drive is not connected.
 * @param {string} action  verb phrase, e.g. "edit it", "use Studio tools on it"
 * @param {string} [folderName]
 * @param {{ kind?: "photo" | "video" }} [options]
 */
export function offlineActionMessage(action, folderName = "", { kind = "photo" } = {}) {
	const name = String(folderName ?? "").trim();
	return name
		? `Connect the drive holding this ${kind} (${name}) to ${action}.`
		: `Connect the drive holding this ${kind} to ${action}.`;
}

/**
 * Calm inline notice inside the video player when a video's original is on a disconnected drive.
 * @param {string} [folderName]
 */
export function offlineVideoMessage(folderName = "") {
	const name = String(folderName ?? "").trim();
	return name ? `Connect the drive (${name}) to play this video` : "Connect the drive to play this video";
}

/**
 * Probes why a media URL failed to load using a 1-byte Range request so an existing file never downloads its body,
 * while a structured JSON error (such as 404 source_folder_not_connected) exposes its error code.
 * @param {string} url
 * @param {{ fetchImpl?: typeof fetch }} [options]
 * @returns {Promise<{ status: number, code: string, message: string }>}
 */
export async function probeMediaError(url, { fetchImpl = (...args) => globalThis.fetch(...args) } = {}) {
	try {
		const response = await fetchImpl(url, { headers: { Range: "bytes=0-0" }, cache: "no-store" });
		const type = response.headers?.get?.("content-type") ?? "";
		if (!response.ok && type.includes("application/json")) {
			const body = await response.json().catch(() => null);
			const err = body?.error ?? null;
			return { status: response.status, code: String(err?.code ?? ""), message: String(err?.message ?? "") };
		}
		await response.body?.cancel?.();
		return { status: response.status, code: "", message: "" };
	} catch {
		return { status: 0, code: "", message: "" };
	}
}
