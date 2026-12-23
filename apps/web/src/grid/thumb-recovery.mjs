// Self-healing thumbnail and tile-row recovery for the virtual library grid:
// remembers thumbnail URLs strictly on img.onload, evicts and retries failed loads with bounded backoff
// (plus immediate recovery on reconnect, visibilitychange, and online), never caches or reuses broken <img>
// nodes, and re-fetches mounted rows whose /library/tiles request failed transiently.

const THUMB_RETRY_DELAYS = [500, 1500, 4000, 10000];
const TILE_RETRY_DELAYS = [1000, 2500, 5000, 10000];

export function stripRetryParam(url) {
	if (!url || !url.includes("_r=")) return url;
	return url
		.replace(/([?&])_r=\d+(&?)/g, (_, sep, tail) => {
			if (sep === "?" && tail === "&") return "?";
			if (sep === "&" && tail === "&") return "&";
			return "";
		})
		.replace(/[?&]$/, "");
}

function setImgSrc(img, url) {
	img.setAttribute?.("src", url);
	if (img.src !== url) img.src = url;
}

/**
 * @param {{
 *   loadedThumbUrls: Map<string, boolean>,
 *   rememberThumbUrl: (url: string) => void,
 *   rows: Map<number, HTMLElement>,
 *   onRetryRow: (row: number, el: HTMLElement) => void,
 *   onRetryCards?: () => boolean,
 *   client?: { onConnection?: (fn: (ev: { recovered: boolean }) => void) => () => void },
 * }} deps
 */
export function createGridRecovery({ loadedThumbUrls, rememberThumbUrl, rows, onRetryRow, onRetryCards = null, client = null }) {
	const thumbState = new WeakMap();
	const activeThumbTimers = new Set();
	const failedRows = new Set();
	let tileRetryTimer = 0;
	let tileRetryAttempt = 0;
	let retryNonce = 0;
	let destroyed = false;

	function retryThumbUrl(canonicalUrl) {
		const sep = canonicalUrl.includes("?") ? "&" : "?";
		return `${canonicalUrl}${sep}_r=${++retryNonce}`;
	}

	function canonicalUrlOf(img, fallbackSrc = "") {
		return thumbState.get(img)?.url || stripRetryParam(fallbackSrc || img?.getAttribute?.("src") || img?.src || "");
	}

	function isBrokenImg(img) {
		if (!img) return true;
		if (thumbState.get(img)?.failed === true) return true;
		return img.complete === true && img.naturalWidth === 0;
	}

	function rowHasBrokenImg(el) {
		for (const img of el?.querySelectorAll?.("img") ?? []) {
			const src = img.getAttribute?.("src") || img.src || "";
			if (src && isBrokenImg(img)) return true;
		}
		return false;
	}

	function cancelThumbTimer(img) {
		const state = thumbState.get(img);
		if (state?.timer) {
			clearTimeout(state.timer);
			activeThumbTimers.delete(state.timer);
			state.timer = 0;
		}
	}

	function cancelRow(row, el) {
		for (const img of el?.querySelectorAll?.("img") ?? []) cancelThumbTimer(img);
		failedRows.delete(row);
	}

	function reloadThumbImg(img, { resetAttempts = false } = {}) {
		if (destroyed || !img || img.isConnected === false) return false;
		const canonical = canonicalUrlOf(img);
		if (!canonical) return false;
		cancelThumbTimer(img);
		const state = bindThumbImg(img, canonical);
		if (resetAttempts) state.attempts = 0;
		state.failed = false;
		loadedThumbUrls.delete(canonical);
		setImgSrc(img, retryThumbUrl(canonical));
		return true;
	}

	function bindThumbImg(img, canonicalUrl) {
		const canonical = stripRetryParam(canonicalUrl);
		let state = thumbState.get(img);
		if (!state) {
			state = { url: canonical, failed: false, attempts: 0, timer: 0 };
			thumbState.set(img, state);
		} else {
			state.url = canonical;
		}
		img.onload = () => {
			cancelThumbTimer(img);
			state.failed = false;
			state.attempts = 0;
			rememberThumbUrl(state.url);
		};
		img.onerror = () => {
			cancelThumbTimer(img);
			loadedThumbUrls.delete(state.url);
			state.failed = true;
			if (destroyed || img.isConnected === false) return;
			if (globalThis.document?.visibilityState === "hidden") return;
			if (state.attempts >= THUMB_RETRY_DELAYS.length) return;
			const delay = THUMB_RETRY_DELAYS[state.attempts++];
			const timer = setTimeout(() => {
				activeThumbTimers.delete(timer);
				if (state.timer === timer) state.timer = 0;
				if (destroyed || img.isConnected === false || !state.failed) return;
				if (globalThis.document?.visibilityState === "hidden") return;
				reloadThumbImg(img);
			}, delay);
			state.timer = timer;
			activeThumbTimers.add(timer);
		};
		if (img.complete === true && img.naturalWidth > 0) {
			state.failed = false;
			rememberThumbUrl(canonical);
		} else if (img.complete === true && img.naturalWidth === 0) {
			state.failed = true;
			loadedThumbUrls.delete(canonical);
		}
		return state;
	}

	function loadImg(img, url) {
		if (!img || !url) return;
		bindThumbImg(img, url);
		setImgSrc(img, url);
		img.removeAttribute?.("data-src");
	}

	function bindRowImgs(el) {
		for (const img of el?.querySelectorAll?.("img") ?? []) {
			if (thumbState.has(img)) continue;
			const rawSrc = img.getAttribute?.("src") || img.src || "";
			if (rawSrc) bindThumbImg(img, rawSrc);
		}
	}

	function scheduleTileRetry() {
		if (destroyed || tileRetryTimer || failedRows.size === 0) return;
		if (globalThis.document?.visibilityState === "hidden") return;
		if (tileRetryAttempt >= TILE_RETRY_DELAYS.length) return;
		const delay = TILE_RETRY_DELAYS[tileRetryAttempt++];
		tileRetryTimer = setTimeout(() => {
			tileRetryTimer = 0;
			if (destroyed || failedRows.size === 0) return;
			if (globalThis.document?.visibilityState === "hidden") return;
			const retryNow = [...failedRows];
			failedRows.clear();
			for (const row of retryNow) {
				const el = rows.get(row);
				if (el) onRetryRow(row, el);
			}
		}, delay);
	}

	function noteRowFailed(row) {
		failedRows.add(row);
		scheduleTileRetry();
	}

	function noteRowReady(row) {
		failedRows.delete(row);
		if (failedRows.size === 0) {
			clearTimeout(tileRetryTimer);
			tileRetryTimer = 0;
			tileRetryAttempt = 0;
		}
	}

	function retryFailed() {
		if (destroyed) return;
		if (onRetryCards?.() === true) return;
		clearTimeout(tileRetryTimer);
		tileRetryTimer = 0;
		tileRetryAttempt = 0;
		const pendingRows = [...failedRows];
		failedRows.clear();
		for (const row of pendingRows) {
			const el = rows.get(row);
			if (el) onRetryRow(row, el);
		}
		for (const el of rows.values()) {
			for (const img of el.querySelectorAll?.("img") ?? []) {
				const src = img.getAttribute?.("src") || img.src || "";
				if (src && isBrokenImg(img)) {
					reloadThumbImg(img, { resetAttempts: true });
				}
			}
		}
	}

	function clear() {
		clearTimeout(tileRetryTimer);
		tileRetryTimer = 0;
		tileRetryAttempt = 0;
		failedRows.clear();
		for (const timer of activeThumbTimers) clearTimeout(timer);
		activeThumbTimers.clear();
	}

	const onVisibilityChange = () => {
		if (globalThis.document?.visibilityState === "visible") retryFailed();
	};
	const onOnline = () => {
		retryFailed();
	};
	globalThis.document?.addEventListener?.("visibilitychange", onVisibilityChange);
	globalThis.window?.addEventListener?.("online", onOnline);
	const offConnection = client?.onConnection?.(({ recovered }) => {
		if (recovered) retryFailed();
	}) ?? (() => {});

	return Object.freeze({
		canonicalUrlOf,
		isBrokenImg,
		rowHasBrokenImg,
		cancelThumbTimer,
		cancelRow,
		loadImg,
		bindRowImgs,
		noteRowFailed,
		noteRowReady,
		retryFailed,
		clear,
		destroy() {
			destroyed = true;
			clear();
			offConnection();
			globalThis.document?.removeEventListener?.("visibilitychange", onVisibilityChange);
			globalThis.window?.removeEventListener?.("online", onOnline);
		},
	});
}
