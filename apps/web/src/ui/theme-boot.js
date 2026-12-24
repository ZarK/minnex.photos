// Synchronous pre-paint theme bootstrap (loaded via <script src="./ui/theme-boot.js"> under CSP script-src 'self').
// Reads the cached viewer preference before the first frame paints so reload never flashes the wrong palette.
(function () {
	try {
		var raw = localStorage.getItem("minnex.photos.viewer");
		var cached = raw ? JSON.parse(raw) : null;
		var pref = cached && (cached["ui.theme"] === "light" || cached["ui.theme"] === "dark") ? cached["ui.theme"] : "system";
		var root = document.documentElement;
		if (pref === "light" || pref === "dark") {
			root.dataset.theme = pref;
		} else {
			delete root.dataset.theme;
		}
		var dark = pref === "dark" || (pref === "system" && window.matchMedia && window.matchMedia("(prefers-color-scheme: dark)").matches);
		root.dataset.resolvedTheme = dark ? "dark" : "light";
		var meta = document.querySelector('meta[name="theme-color"]');
		if (meta) meta.setAttribute("content", dark ? "#1e1b18" : "#faf8f3");
	} catch (_) {
		// Private browsing or blocked storage falls back cleanly to CSS color-scheme: light dark.
	}
})();
