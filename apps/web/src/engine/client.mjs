// The one way the app reaches the engine (AM20 Part 1.2): fetch to /api/app on the page's own origin.
// A newer request of the same surface cancels the older one; every failure is an EngineError.
import { appBasePath } from "./base-path.mjs";

export class EngineError extends Error {
	constructor(message, { status = 0, code = "engine_unreachable", details = null, field = null, hint = null } = {}) {
		super(message);
		this.name = "EngineError";
		this.status = status;
		this.code = code;
		this.details = details;
		this.field = field;
		this.hint = hint;
	}
}

/**
 * 503 error codes that indicate Minnex Photos itself (or the gateway routing to it) is unavailable, draining,
 * or still starting up. Domain-specific 503 codes emitted by the sidecar for optional/auxiliary services
 * (e.g. studio_unavailable, node_unavailable, contacts_unavailable, pack_install_failed, library_query_unavailable,
 * map_not_available, peer_offline, dashboard_open_failed) must not trigger the global reconnecting banner.
 */
const RECONNECT_503_CODES = new Set([
	"http_error",
	"app_unavailable",
	"service_unavailable",
	"draining",
	"library_not_ready",
]);

/**
 * @param {{ fetchImpl?: typeof fetch, base?: string }} [options]
 */
export function createClient({ fetchImpl = (...args) => globalThis.fetch(...args), base } = {}) {
	const running = new Map();
	/** @type {"online" | "reconnecting" | "unauthorized"} */
	let connection = "online";
	const connectionListeners = new Set();

	function setConnection(next) {
		if (next === connection) return;
		const previous = connection;
		connection = next;
		const recovered = next === "online" && previous !== "online";
		for (const listener of [...connectionListeners]) {
			try {
				listener({ state: next, previous, recovered });
			} catch (err) {
				console.error(err);
			}
		}
	}

	/**
	 * @param {string} path  a path under /api/app, with its query string
	 * @param {{ method?: string, body?: unknown, surface?: string, binary?: string, signal?: AbortSignal, keepalive?: boolean }} [options]
	 *   surface: requests of one surface supersede each other; binary: the content type to take as an ArrayBuffer
	 */
	async function request(path, { method = "GET", body, surface, binary, signal, keepalive } = {}) {
		let controller = null;
		if (surface !== undefined) {
			running.get(surface)?.abort();
			controller = new AbortController();
			running.set(surface, controller);
			signal?.addEventListener("abort", () => controller.abort(), { once: true });
		}
		const headers = { Accept: binary ? `${binary}, application/json` : "application/json" };
		if (body !== undefined) headers["Content-Type"] = "application/json";
		let response;
		try {
			const prefix = base ?? appBasePath();
			response = await fetchImpl(`${prefix}/api/app${path}`, {
				method,
				headers,
				body: body === undefined ? undefined : JSON.stringify(body),
				signal: controller?.signal ?? signal,
				credentials: "same-origin",
				...(keepalive ? { keepalive: true } : {}),
			});
		} catch (error) {
			if (error?.name === "AbortError") throw error;
			setConnection("reconnecting");
			throw new EngineError("The engine could not be reached.", { details: String(error) });
		} finally {
			if (controller !== null && running.get(surface) === controller) running.delete(surface);
		}
		const type = response.headers.get("content-type") ?? "";
		if (!response.ok) {
			let error = null;
			try {
				error = (await response.json())?.error ?? null;
			} catch {
				// The body was not JSON.
			}
			// The engine dropped this request for a newer one of the same surface: the same as cancelling it here.
			if (error?.code === "request_superseded") throw new DOMException(error.message, "AbortError");
			const code = error?.code ?? "http_error";
			if (response.status === 401) {
				setConnection("unauthorized");
			} else if (response.status === 502 || (response.status === 503 && RECONNECT_503_CODES.has(code))) {
				setConnection("reconnecting");
			}
			throw new EngineError(error?.message ?? `The engine answered ${response.status}.`, {
				status: response.status,
				code,
				details: error?.details ?? null,
				field: error?.field ?? null,
				hint: error?.hint ?? null,
			});
		}
		setConnection("online");
		if (binary && type.startsWith(binary)) return response.arrayBuffer();
		return response.status === 204 ? null : response.json();
	}

	return Object.freeze({
		get: (path, options) => request(path, options),
		post: (path, body, options) => request(path, { ...options, method: "POST", body }),
		patch: (path, body, options) => request(path, { ...options, method: "PATCH", body }),
		request,
		connectionState: () => connection,
		onConnection(listener) {
			if (typeof listener !== "function") return () => {};
			connectionListeners.add(listener);
			return () => {
				connectionListeners.delete(listener);
			};
		},
	});
}

/** The query string of a set of parameters, leaving out empty ones. */
export function query(params) {
	const search = new URLSearchParams();
	for (const [key, value] of Object.entries(params)) {
		if (value === undefined || value === null || value === "") continue;
		search.set(key, String(value));
	}
	const text = search.toString();
	return text ? `?${text}` : "";
}
