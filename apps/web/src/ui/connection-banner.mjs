// Non-blocking connection recovery and session-expired pill backed by client.mjs health transitions.
import { appBasePath } from "../engine/base-path.mjs";

const DEFAULT_PROBE_MS = 3000;
/** Minnex Node gateway pairing path at the gateway origin root (intentionally outside the /photos subpath). */
const GATEWAY_RECONNECT_PATH = "/pair?app=photos";

/**
 * Mounts a quiet status pill that surfaces sidecar/network disconnects ("Reconnecting to Minnex Photos...")
 * and expired gateway sessions ("Session expired" with a one-click Reconnect link to /pair?app=photos).
 *
 * @param {{
 *   client: { connectionState?: () => string, onConnection?: (fn: (ev: { state: string, previous: string, recovered: boolean }) => void) => () => void, get?: (path: string, opts?: object) => Promise<unknown> },
 *   basePath?: () => string,
 *   onRecover?: () => void,
 *   root?: HTMLElement,
 *   probeMs?: number,
 *   reload?: () => void,
 * }} options
 */
export function mountConnectionBanner({
	client,
	basePath = appBasePath,
	onRecover = null,
	root = globalThis.document?.body ?? null,
	probeMs = DEFAULT_PROBE_MS,
	reload = () => globalThis.location?.reload?.(),
} = {}) {
	if (!root || !client || typeof globalThis.document?.createElement !== "function") {
		return Object.freeze({ el: null, destroy() {} });
	}

	const el = document.createElement("div");
	el.className = "app-conn";
	el.hidden = true;
	el.dataset.testid = "connection-banner";
	root.append(el);

	let destroyed = false;
	let probeTimer = 0;
	let probeController = null;

	function stopProbe() {
		clearTimeout(probeTimer);
		probeTimer = 0;
		probeController?.abort();
		probeController = null;
	}

	function scheduleProbe(delay = probeMs) {
		if (destroyed || probeTimer || probeController || typeof client.get !== "function") return;
		if (client.connectionState?.() !== "reconnecting") return;
		if (globalThis.document?.visibilityState === "hidden") return;
		probeTimer = setTimeout(() => {
			probeTimer = 0;
			void runProbe();
		}, delay);
	}

	async function runProbe() {
		if (destroyed || probeController || typeof client.get !== "function") return;
		if (client.connectionState?.() !== "reconnecting") return;
		if (globalThis.document?.visibilityState === "hidden") return;
		const controller = new AbortController();
		probeController = controller;
		try {
			await client.get("/ready", { signal: controller.signal });
		} catch {
			// client.mjs keeps the state updated; schedule next bounded probe if still reconnecting.
		} finally {
			if (probeController === controller) probeController = null;
			if (!destroyed && client.connectionState?.() === "reconnecting") {
				scheduleProbe(probeMs);
			}
		}
	}

	function isGatewayMount() {
		const prefix = String(basePath() ?? "");
		return prefix === "/photos" || prefix.startsWith("/photos/");
	}

	function render(state) {
		if (destroyed) return;
		if (state === "reconnecting") {
			el.hidden = false;
			el.dataset.state = "reconnecting";
			el.setAttribute("role", "status");
			el.setAttribute("aria-live", "polite");
			el.innerHTML = '<span class="app-conn-dot" aria-hidden="true"></span><span>Reconnecting to Minnex Photos...</span>';
			scheduleProbe(probeMs);
			return;
		}
		if (state === "unauthorized") {
			stopProbe();
			el.hidden = false;
			el.dataset.state = "unauthorized";
			el.setAttribute("role", "alert");
			el.setAttribute("aria-live", "assertive");
			if (isGatewayMount()) {
				el.innerHTML = `<span>Session expired</span><a class="app-conn-action" href="${GATEWAY_RECONNECT_PATH}" data-testid="connection-reconnect">Reconnect</a>`;
			} else {
				el.innerHTML = '<span>Session expired</span><button type="button" class="app-conn-action" data-conn-reload data-testid="connection-reload">Reload</button>';
			}
			return;
		}
		stopProbe();
		el.hidden = true;
		delete el.dataset.state;
		el.removeAttribute("role");
		el.removeAttribute("aria-live");
		el.innerHTML = "";
	}

	const onClick = (event) => {
		if (event.target?.closest?.("[data-conn-reload]")) {
			reload?.();
		}
	};
	el.addEventListener("click", onClick);

	const onVisibilityOrOnline = () => {
		if (destroyed || client.connectionState?.() !== "reconnecting") return;
		if (globalThis.document?.visibilityState === "hidden") return;
		clearTimeout(probeTimer);
		probeTimer = 0;
		void runProbe();
	};
	globalThis.document?.addEventListener?.("visibilitychange", onVisibilityOrOnline);
	globalThis.window?.addEventListener?.("online", onVisibilityOrOnline);

	const unsubscribe = client.onConnection?.(({ state, recovered }) => {
		render(state);
		if (recovered) onRecover?.();
	}) ?? (() => {});

	const initial = client.connectionState?.() ?? "online";
	if (initial !== "online") render(initial);

	return Object.freeze({
		el,
		destroy() {
			if (destroyed) return;
			destroyed = true;
			stopProbe();
			unsubscribe();
			el.removeEventListener("click", onClick);
			globalThis.document?.removeEventListener?.("visibilitychange", onVisibilityOrOnline);
			globalThis.window?.removeEventListener?.("online", onVisibilityOrOnline);
			el.remove();
		},
	});
}
