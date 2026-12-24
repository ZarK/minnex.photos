import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

import { click, Element, installDocument } from "./mini-dom.mjs";
import { createPrefs } from "../../apps/web/src/shell/prefs.mjs";
import {
	applyTheme,
	normalizeTheme,
	resolvedTheme,
	THEME_COLORS,
	THEME_OPTIONS,
} from "../../apps/web/src/ui/theme.mjs";
import {
	createApplicationMenuTemplate,
	createElectronWindowOptions,
} from "../../apps/desktop/src/main/desktop-main.mjs";
import { handleSetThemeRequest } from "../../apps/desktop/src/main/folder-picker.mjs";

const rootDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };
const { mount: mountSettings, resolveSettingsTarget } = await import("../../apps/web/src/settings/settings-page.mjs");
const { mountShell } = await import("../../apps/web/src/shell/shell.mjs");

const settle = () => new Promise((resolve) => setTimeout(resolve, 25));

test("theme helpers normalize values, update root attributes, meta theme-color, and desktop bridge", () => {
	assert.equal(normalizeTheme("light"), "light");
	assert.equal(normalizeTheme("dark"), "dark");
	assert.equal(normalizeTheme("system"), "system");
	assert.equal(normalizeTheme("unknown"), "system");
	assert.equal(normalizeTheme(null), "system");

	const prevMatchMedia = globalThis.matchMedia;
	const prevDesktop = globalThis.minnexDesktop;
	const meta = new Element("meta");
	meta.setAttribute("name", "theme-color");
	meta.setAttribute("content", "#faf8f3");
	body.append(meta);

	const desktopCalls = [];
	globalThis.minnexDesktop = { setTheme: (mode) => desktopCalls.push(mode) };
	try {
		globalThis.matchMedia = () => ({ matches: true });
		assert.equal(resolvedTheme("system"), "dark");
		assert.equal(resolvedTheme("light"), "light");

		applyTheme("dark");
		assert.equal(document.documentElement.dataset.theme, "dark");
		assert.equal(document.documentElement.dataset.resolvedTheme, "dark");
		assert.equal(meta.getAttribute("content"), THEME_COLORS.dark);

		applyTheme("light");
		assert.equal(document.documentElement.dataset.theme, "light");
		assert.equal(document.documentElement.dataset.resolvedTheme, "light");
		assert.equal(meta.getAttribute("content"), THEME_COLORS.light);

		applyTheme("system");
		assert.equal(document.documentElement.dataset.theme, undefined);
		assert.equal(document.documentElement.dataset.resolvedTheme, "dark");
		assert.equal(meta.getAttribute("content"), THEME_COLORS.dark);

		assert.deepEqual(desktopCalls, ["dark", "light", "system"]);
	} finally {
		meta.remove();
		globalThis.matchMedia = prevMatchMedia;
		globalThis.minnexDesktop = prevDesktop;
	}
});

test("Settings Viewing & Privacy exposes Appearance (System / Light / Dark), persists ui.theme immediately, and supports deep-linking", async () => {
	assert.deepEqual(resolveSettingsTarget({ params: new URLSearchParams("part=appearance") }), { tab: "viewing", anchor: "appearance" });
	assert.deepEqual(resolveSettingsTarget({ hash: "#settings/theme" }), { tab: "viewing", anchor: null });

	const writes = [];
	const viewPrefs = createPrefs({
		intent: {
			settings: async () => ({ viewer: {} }),
			setSetting: async (key, value) => writes.push({ key, value }),
		},
		storage: null,
		delayMs: 500,
	});
	assert.equal(viewPrefs.get("ui.theme"), "system");

	const host = new Element("div");
	body.append(host);
	const page = mountSettings(host, {
		prefs: viewPrefs,
		status: () => {},
		engine: {
			client: { get: async () => ({}), post: async () => ({}) },
			geodata: { detail: { status: async () => ({ automatic: false }) } },
			libraryFolders: async () => ({ library: "/tmp/lib", previews: "/tmp/cache", previewsInLibrary: false, previewsInLibraryNextStart: false, databaseBytes: 0, thumbnailCacheBytes: 0, thumbnailCacheFiles: 0, canOpenFolder: false, warnings: [] }),
			library: { dimensions: async () => ({ dimensions: [] }), counts: async () => ({ counts: {} }) },
			intent: { settings: async () => ({ library: {}, viewer: {} }), setSetting: async () => ({}) },
		},
	});
	page.show({ params: new URLSearchParams("part=appearance") });
	await settle();

	const appearance = host.querySelector('[data-testid="settings-appearance"]');
	assert.ok(appearance, "Appearance section renders in Viewing & Privacy");
	const radios = appearance.querySelectorAll('[role="radio"]');
	assert.deepEqual(radios.map((el) => el.dataset.theme), THEME_OPTIONS.map(([k]) => k));
	assert.equal(appearance.querySelector('[data-theme="system"]').getAttribute("aria-checked"), "true");

	await click(appearance.querySelector('[data-theme="light"]'));
	assert.equal(viewPrefs.get("ui.theme"), "light");
	assert.equal(document.documentElement.dataset.theme, "light");
	assert.equal(appearance.querySelector('[data-theme="light"]').getAttribute("aria-checked"), "true");
	assert.deepEqual(writes.at(-1), { key: "ui.theme", value: "light" });

	await click(appearance.querySelector('[data-theme="dark"]'));
	assert.equal(viewPrefs.get("ui.theme"), "dark");
	assert.equal(document.documentElement.dataset.theme, "dark");
	assert.deepEqual(writes.at(-1), { key: "ui.theme", value: "dark" });

	await click(appearance.querySelector('[data-theme="system"]'));
	assert.equal(viewPrefs.get("ui.theme"), "system");
	assert.equal(document.documentElement.dataset.theme, undefined);

	host.remove();
});

test("Sidebar quick Appearance switcher opens System / Light / Dark menu and syncs with desktop menu callbacks", async () => {
	const prevDesktop = globalThis.minnexDesktop;
	let desktopListener = null;
	const desktopSent = [];
	globalThis.minnexDesktop = {
		setTheme: (mode) => desktopSent.push(mode),
		onThemeChange: (cb) => {
			desktopListener = cb;
			return () => { desktopListener = null; };
		},
	};
	const prevAddEventListener = globalThis.addEventListener;
	globalThis.addEventListener = () => {};
	globalThis.innerWidth = 1280;

	const ctl = new Element("div");
	ctl.className = "theme-ctl";
	const toggleBtn = new Element("button");
	toggleBtn.className = "theme-btn";
	toggleBtn.setAttribute("data-theme-toggle", "");
	const menu = new Element("div");
	menu.className = "theme-menu";
	menu.hidden = true;
	ctl.append(toggleBtn, menu);
	const nav = new Element("nav");
	const tabbar = new Element("nav");
	const topbar = new Element("header");
	body.append(ctl, nav, tabbar, topbar);

	try {
		mountShell(
			{ nav, tabbar, topbar },
			{
				state: { groupBy: "date", layout: "days", sort: "new", target: 176, stackLevel: "moments", photoLayout: "days" },
				filterCount: () => 0,
				refresh() {},
			},
			{ onGo() {} },
		);

		assert.equal(toggleBtn.getAttribute("aria-expanded"), "false");
		assert.equal(menu.hidden, true);

		await click(toggleBtn);
		assert.equal(toggleBtn.getAttribute("aria-expanded"), "true");
		assert.equal(menu.hidden, false);
		assert.deepEqual(menu.querySelectorAll("[data-theme-pick]").map((el) => el.dataset.themePick), ["system", "light", "dark"]);

		await click(menu.querySelector('[data-theme-pick="light"]'));
		assert.equal(document.documentElement.dataset.theme, "light");
		assert.equal(toggleBtn.getAttribute("aria-label"), "Appearance: Light");
		assert.equal(menu.hidden, true);
		assert.equal(desktopSent.at(-1), "light");

		assert.equal(typeof desktopListener, "function", "shell subscribes to desktop theme menu events");
		desktopListener("dark");
		assert.equal(document.documentElement.dataset.theme, "dark");
		assert.equal(toggleBtn.getAttribute("aria-label"), "Appearance: Dark");

		// Restore system so following tests start clean.
		desktopListener("system");
		assert.equal(document.documentElement.dataset.theme, undefined);
	} finally {
		ctl.remove();
		nav.remove();
		tabbar.remove();
		topbar.remove();
		globalThis.minnexDesktop = prevDesktop;
		globalThis.addEventListener = prevAddEventListener;
	}
});

test("Desktop View menu includes Appearance radio items, dark window background avoids light flash, and theme IPC validates origin", async () => {
	const lightOpts = createElectronWindowOptions({ platform: "darwin", dark: false });
	const darkOpts = createElectronWindowOptions({ platform: "darwin", dark: true });
	assert.equal(lightOpts.backgroundColor, "#faf8f3");
	assert.equal(darkOpts.backgroundColor, "#1e1b18");

	const picked = [];
	const menu = createApplicationMenuTemplate({
		platform: "darwin",
		theme: "dark",
		actions: { setTheme: (mode) => picked.push(mode) },
	});
	const viewMenu = menu.find((item) => item.label === "View");
	const appearanceMenu = viewMenu.submenu.find((item) => item.label === "Appearance");
	assert.ok(appearanceMenu, "View menu exposes Appearance submenu");
	assert.deepEqual(
		appearanceMenu.submenu.map((item) => [item.label, item.type, item.checked]),
		[
			["System", "radio", false],
			["Light", "radio", false],
			["Dark", "radio", true],
		],
	);
	for (const item of appearanceMenu.submenu) item.click();
	assert.deepEqual(picked, ["system", "light", "dark"]);

	// IPC origin enforcement on handleSetThemeRequest.
	const applied = [];
	const wc = {};
	const res = await handleSetThemeRequest(
		{ localPort: 41234, window: {}, windowDestroyed: false, windowWebContents: wc, setTheme: (t) => { applied.push(t); return t; } },
		{ sender: wc, senderFrameUrl: "http://127.0.0.1:41234/", isMainFrame: true, options: { theme: "dark" } },
	);
	assert.equal(res, "dark");
	assert.deepEqual(applied, ["dark"]);

	await assert.rejects(
		() => handleSetThemeRequest(
			{ localPort: 41234, window: {}, windowDestroyed: false, windowWebContents: wc, setTheme: () => {} },
			{ sender: wc, senderFrameUrl: "https://remote.example/photos/", isMainFrame: true, options: { theme: "dark" } },
		),
		/local app origin/,
	);
});

test("Dark-mode CSS uses semantic theme tokens instead of hardcoded light backgrounds on key surfaces", () => {
	const tokens = fs.readFileSync(path.join(rootDir, "apps/web/src/ui/tokens.css"), "utf8");
	const proto = fs.readFileSync(path.join(rootDir, "apps/web/src/ui/prototype.css"), "utf8");
	const facets = fs.readFileSync(path.join(rootDir, "apps/web/src/facets/facets.css"), "utf8");
	const activity = fs.readFileSync(path.join(rootDir, "apps/web/src/activity/activity.css"), "utf8");
	const photo = fs.readFileSync(path.join(rootDir, "apps/web/src/photo/photo.css"), "utf8");
	const indexHtml = fs.readFileSync(path.join(rootDir, "apps/web/src/index.html"), "utf8");

	assert.match(tokens, /--bg:\s*light-dark\(#faf8f3,\s*#1e1b18\)/, "dark canvas uses lifted warm charcoal");
	assert.match(tokens, /--accent-bg:\s*light-dark\(/, "chosen facet chip token is theme-aware");
	assert.match(tokens, /--surface-glass:\s*light-dark\(/, "sticky glass surface token is theme-aware");
	assert.match(tokens, /--sticker-bg:\s*light-dark\(/, "tile sticker token is theme-aware");
	assert.match(tokens, /--seg-on-bg:\s*light-dark\(/, "active segmented control token avoids glaring white in dark mode");

	assert.doesNotMatch(proto, /\.minibar\s*\{[^}]*rgba\(250,\s*248,\s*243/, "minibar must not hardcode light background");
	assert.doesNotMatch(proto, /\.stk\s*\{[^}]*background:\s*#fffdf8/, "photo stickers must not hardcode light background");
	assert.doesNotMatch(proto, /\.hb i\s*\{[^}]*rgba\(42,\s*33,\s*24/, "When histogram bars must not hardcode dark brown ink");
	assert.doesNotMatch(proto, /body\.mobile \.tabbar\s*\{[^}]*rgba\(250,\s*248,\s*243/, "mobile tabbar must not hardcode light background");
	assert.doesNotMatch(facets, /--accent-bg,\s*#f3ead6/, "chosen facet chip must rely on theme-aware --accent-bg");
	assert.doesNotMatch(activity, /\.act-hero-card\s*\{[^}]*#fffdf8/, "activity hero card must not hardcode light background");
	assert.doesNotMatch(activity, /\.act-queued-strip\s*\{[^}]*#f5f1e8/, "activity queued strip must not hardcode light background");
	assert.match(photo, /:root\[data-theme="dark"\] \.viewer aside\s*\{\s*color-scheme:\s*dark;\s*\}/, "photo details drawer respects dark theme");
	assert.match(indexHtml, /<script src="\.\/ui\/theme-boot\.js"><\/script>/, "index.html loads CSP-safe pre-paint theme bootstrap");
	assert.doesNotMatch(indexHtml, /<script(?![^>]*\bsrc=)[^>]*>/, "index.html stays free of inline scripts under script-src 'self'");
});
