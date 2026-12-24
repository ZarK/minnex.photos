// Appearance theme management ("system" | "light" | "dark"): keeps :root[data-theme],
// :root[data-resolved-theme], <meta name="theme-color">, desktop nativeTheme, and all UI switchers in sync.

export const THEME_OPTIONS = Object.freeze([
	Object.freeze(["system", "System", "Follow your computer’s light or dark setting."]),
	Object.freeze(["light", "Light", "Warm paper palette for bright rooms."]),
	Object.freeze(["dark", "Dark", "Low-glare warm charcoal palette for dim rooms."]),
]);

export const THEME_COLORS = Object.freeze({
	light: "#faf8f3",
	dark: "#1e1b18",
});

export const THEME_ICONS = Object.freeze({
	system: '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.35" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="8" cy="8" r="5.5"/><path d="M8 2.5a5.5 5.5 0 0 1 0 11Z" fill="currentColor" stroke="none"/></svg>',
	light: '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.35" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="8" cy="8" r="3"/><path d="M8 1.5v1.6M8 12.9v1.6M1.5 8h1.6M12.9 8h1.6M3.4 3.4l1.1 1.1M11.5 11.5l1.1 1.1M12.6 3.4l-1.1 1.1M4.5 11.5l-1.1 1.1"/></svg>',
	dark: '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.35" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M13.2 9.6A5.6 5.6 0 1 1 6.4 2.8a4.4 4.4 0 1 0 6.8 6.8Z"/></svg>',
});

export const THEME_LABELS = Object.freeze({
	system: "System",
	light: "Light",
	dark: "Dark",
});

/** Normalizes any stored or incoming value to "system", "light", or "dark". */
export function normalizeTheme(value) {
	return value === "light" || value === "dark" ? value : "system";
}

/** Resolves the effective light/dark palette for a preference given the current media query. */
export function resolvedTheme(pref) {
	const mode = normalizeTheme(pref);
	if (mode === "light" || mode === "dark") return mode;
	try {
		return globalThis.matchMedia?.("(prefers-color-scheme: dark)")?.matches ? "dark" : "light";
	} catch {
		return "light";
	}
}

/**
 * Applies a theme preference to the document, theme-color meta tag, and optional desktop shell.
 * @param {string} pref
 * @param {{ syncDesktop?: boolean, notify?: boolean }} [options]
 * @returns {"system" | "light" | "dark"}
 */
export function applyTheme(pref, { syncDesktop = true, notify = true } = {}) {
	const mode = normalizeTheme(pref);
	const resolved = resolvedTheme(mode);
	const root = globalThis.document?.documentElement;
	if (root) {
		if (mode === "system") delete root.dataset.theme;
		else root.dataset.theme = mode;
		root.dataset.resolvedTheme = resolved;
	}
	const meta = globalThis.document?.querySelector?.('meta[name="theme-color"]');
	if (meta) meta.setAttribute("content", THEME_COLORS[resolved]);
	if (syncDesktop && typeof globalThis.minnexDesktop?.setTheme === "function") {
		Promise.resolve(globalThis.minnexDesktop.setTheme(mode)).catch(() => undefined);
	}
	if (notify && typeof globalThis.dispatchEvent === "function" && typeof globalThis.CustomEvent === "function") {
		globalThis.dispatchEvent(new CustomEvent("minnex:themechange", { detail: { theme: mode, resolved } }));
	}
	return mode;
}

/**
 * Keeps :root[data-resolved-theme] and <meta name="theme-color"> synced when the OS toggles appearance in System mode.
 * @param {() => string} getPref
 * @returns {() => void}
 */
export function watchSystemTheme(getPref) {
	let mq = null;
	try {
		mq = globalThis.matchMedia?.("(prefers-color-scheme: dark)") ?? null;
	} catch {
		mq = null;
	}
	if (!mq || typeof mq.addEventListener !== "function") return () => {};
	const onChange = () => {
		if (normalizeTheme(getPref()) === "system") {
			applyTheme("system", { syncDesktop: false, notify: true });
		}
	};
	mq.addEventListener("change", onChange);
	return () => mq.removeEventListener("change", onChange);
}
