// Active mount prefix for standalone ("/") and gateway subpath ("/photos/") deployments.

const KNOWN_SUBPATH = "/photos";

/** Normalizes a path prefix to "" (root) or "/segment" without a trailing slash. */
function normalizeBase(raw) {
	if (!raw) return "";
	let pathname = String(raw);
	try {
		pathname = new URL(pathname, "http://app").pathname;
	} catch {
		// Keep raw value when not a valid URL reference.
	}
	const trimmed = pathname.replace(/\/+$/, "");
	return trimmed === "/" ? "" : trimmed;
}

/**
 * Returns the active application base path without a trailing slash ("" at root, "/photos" under the gateway).
 * Reads `<base href>` when present, falling back to a `/photos` prefix on `location.pathname`.
 */
export function appBasePath() {
	const baseHref = globalThis.document?.querySelector?.("base")?.getAttribute?.("href");
	if (typeof baseHref === "string" && baseHref.length > 0) {
		return normalizeBase(baseHref);
	}
	const pathname = globalThis.location?.pathname ?? "";
	if (pathname === KNOWN_SUBPATH || pathname.startsWith(`${KNOWN_SUBPATH}/`)) {
		return KNOWN_SUBPATH;
	}
	return "";
}

/**
 * Resolves a root-relative API, asset, or app path against the active mount prefix.
 * Leaves already-prefixed paths and absolute URLs untouched.
 */
export function appUrl(path) {
	if (!path) return path;
	if (/^(?:[a-z][a-z0-9+.-]*:|\/\/)/i.test(path)) return path;
	const base = appBasePath();
	const normalized = path.startsWith("/") ? path : `/${path}`;
	if (!base) return normalized;
	if (normalized === base || normalized.startsWith(`${base}/`) || normalized.startsWith(`${base}?`)) {
		return normalized;
	}
	return `${base}${normalized}`;
}

/**
 * Strips the active mount prefix from a browser path (preserving any query string or hash)
 * so internal SPA routes always start from "/".
 */
export function stripBasePath(path) {
	if (!path) return "/";
	const base = appBasePath();
	if (!base) return path.startsWith("/") ? path : `/${path}`;
	const cut = path.search(/[?#]/);
	const pathname = cut >= 0 ? path.slice(0, cut) : path;
	const rest = cut >= 0 ? path.slice(cut) : "";
	if (pathname === base) return `/${rest}`;
	if (pathname.startsWith(`${base}/`)) {
		const stripped = pathname.slice(base.length) || "/";
		return `${stripped}${rest}`;
	}
	return `${pathname || "/"}${rest}`;
}

/**
 * Converts an internal SPA path ("/", "/people/123?tab=faces") to a browser URL under the active mount prefix.
 * Root maps to "/photos/" when mounted under "/photos" so relative references stay inside the subpath.
 */
export function withBasePath(path) {
	const internal = stripBasePath(path || "/");
	const base = appBasePath();
	if (!base) return internal;
	if (internal === "/") return `${base}/`;
	if (internal.startsWith("/?") || internal.startsWith("/#")) return `${base}/${internal.slice(1)}`;
	return `${base}${internal}`;
}
