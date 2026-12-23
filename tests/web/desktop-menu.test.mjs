import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";

import {
	buildDesktopMcpSetupSnippet,
	createApplicationMenuTemplate,
	createDesktopHelpActions,
	createElectronWindowOptions,
} from "../../apps/desktop/src/main/desktop-main.mjs";
import {
	resolvePhotosDataDir,
	resolvePhotosDesktopUserDataDir,
	resolvePhotosLogsDir,
} from "../../apps/desktop/src/main/shell-config.mjs";
import { runGenerateSurfacesDocs } from "../../scripts/docs/generate-surfaces-docs.mjs";

test("createElectronWindowOptions enables autoHideMenuBar on win32 and linux and omits it on darwin", () => {
	const win = createElectronWindowOptions({ platform: "win32" });
	const linux = createElectronWindowOptions({ platform: "linux" });
	const mac = createElectronWindowOptions({ platform: "darwin" });

	assert.equal(win.autoHideMenuBar, true);
	assert.equal(linux.autoHideMenuBar, true);
	assert.equal("autoHideMenuBar" in mac, false);
});

test("createApplicationMenuTemplate builds Edit, View, Window, and Help menus across win32, darwin, and linux", () => {
	for (const platform of ["win32", "darwin", "linux"]) {
		const called = [];
		const template = createApplicationMenuTemplate({
			platform,
			actions: {
				openLocalApiReference: () => called.push("Local API Reference"),
				openLocalApiReferenceInBrowser: () =>
					called.push("Open API Reference in Browser"),
				copyMcpSetup: () => called.push("Copy MCP Setup"),
				openDataFolder: () => called.push("Open Data Folder"),
				openLogsFolder: () => called.push("Open Logs Folder"),
				openThirdPartyNotices: () => called.push("Third-Party Notices"),
			},
		});

		if (platform === "darwin") {
			assert.equal(template[0].role, "appMenu");
		} else {
			assert.equal(template[0].label, "File");
			assert.deepEqual(template[0].submenu, [{ role: "quit" }]);
		}

		assert.deepEqual(
			template.slice(1).map((m) => m.label),
			["Edit", "View", "Window", "Help"],
		);

		const helpSubmenu = template[4].submenu.filter((item) => item.label);
		const expectedHelpLabels = [
			"Local API Reference",
			"Open API Reference in Browser",
			"Copy MCP Setup",
			"Open Data Folder",
			"Open Logs Folder",
			"Third-Party Notices",
		];
		assert.deepEqual(
			helpSubmenu.map((item) => item.label),
			expectedHelpLabels,
		);
		for (const item of helpSubmenu) {
			item.click();
		}
		assert.deepEqual(called, expectedHelpLabels);
	}
});

test("resolvePhotosDesktopUserDataDir keeps Electron userData inside the Minnex local folder on win32, darwin, and linux", () => {
	const home = path.resolve("/home/u");
	const local = path.resolve("/local");
	const xdg = path.resolve("/xdg-data");
	const root = path.resolve("/minnex-local-root");
	assert.equal(
		resolvePhotosDesktopUserDataDir({ env: { HOME: home, LOCALAPPDATA: local }, platform: "win32" }),
		path.join(local, "Minnex", "Photos", "Desktop"),
	);
	assert.equal(
		resolvePhotosDesktopUserDataDir({ env: { HOME: home }, platform: "darwin" }),
		path.join(home, "Library", "Application Support", "Minnex", "Photos", "Desktop"),
	);
	assert.equal(
		resolvePhotosDesktopUserDataDir({ env: { HOME: home }, platform: "linux" }),
		path.join(home, ".local", "share", "minnex", "photos", "desktop"),
	);
	assert.equal(
		resolvePhotosDesktopUserDataDir({ env: { HOME: home, XDG_DATA_HOME: xdg }, platform: "linux" }),
		path.join(xdg, "minnex", "photos", "desktop"),
	);
	// MINNEX_LOCAL_ROOT overrides every platform default; a relative override is ignored.
	for (const platform of ["win32", "darwin", "linux"]) {
		assert.equal(
			resolvePhotosDesktopUserDataDir({ env: { HOME: home, LOCALAPPDATA: local, MINNEX_LOCAL_ROOT: root }, platform }),
			path.join(root, "Photos", "Desktop"),
		);
	}
	assert.equal(
		resolvePhotosDesktopUserDataDir({ env: { HOME: home, MINNEX_LOCAL_ROOT: "relative" }, platform: "linux" }),
		path.join(home, ".local", "share", "minnex", "photos", "desktop"),
	);
});

test("createDesktopHelpActions and storage folder resolvers handle positive flows and negative failure states", async () => {
	const tmp = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-help-unit-"));
	try {
		const dataDir = path.join(tmp, "Photos");
		const localRoot = path.join(tmp, "Local");
		fs.mkdirSync(dataDir, { recursive: true });

		assert.equal(
			resolvePhotosDataDir({
				env: { MINNEX_HOME: tmp },
				platform: "win32",
			}),
			dataDir,
		);
		assert.equal(
			resolvePhotosLogsDir({
				env: { MINNEX_LOCAL_ROOT: localRoot },
				platform: "linux",
			}),
			path.join(localRoot, "Photos", "Logs"),
		);

		const appsDir = path.join(tmp, "Apps");
		fs.mkdirSync(appsDir, { recursive: true });
		fs.writeFileSync(
			path.join(appsDir, "photos.json"),
			JSON.stringify({
				mcp: { command: "/opt/minnex/photos/minnex-photos", args: ["mcp"] },
			}),
			"utf8",
		);
		const snippet = JSON.parse(
			buildDesktopMcpSetupSnippet({
				env: { MINNEX_APPS_DIR: appsDir },
				platform: "linux",
				resourcesDir: null,
			}),
		);
		assert.deepEqual(snippet, {
			mcpServers: {
				"minnex-photos": {
					command: "/opt/minnex/photos/minnex-photos",
					args: ["mcp"],
				},
			},
		});

		// Negative cases on createDesktopHelpActions and runGenerateSurfacesDocs.
		const dialogMessages = [];
		const noEngineHelp = createDesktopHelpActions({
			getWindow: () => null,
			getAppUrl: () => null,
			dialog: {
				showMessageBox: (opts) => {
					dialogMessages.push(opts.message);
					return Promise.resolve({ response: 0 });
				},
			},
			shell: {
				openPath: async () => {
					throw new Error("Explorer crashed");
				},
			},
			clipboard: {
				writeText: () => undefined,
			},
			getEnv: () => ({
				MINNEX_SIDECAR_URL: "http://127.0.0.1:0",
				MINNEX_PHOTOS_HOME: path.join(tmp, "MissingData"),
				MINNEX_LOCAL_ROOT: localRoot,
				MINNEX_APPS_DIR: appsDir,
			}),
		});
		assert.deepEqual(await noEngineHelp.openLocalApiReference(), {
			ok: false,
			reason: "engine_unavailable",
		});
		assert.equal((await noEngineHelp.openDataFolder()).reason, "folder_missing");
		const rejectedLogs = await noEngineHelp.openLogsFolder();
		assert.equal(rejectedLogs.ok, false);
		assert.match(rejectedLogs.reason, /Explorer crashed/);
		assert.equal(noEngineHelp.copyMcpSetup().ok, true);
		assert.deepEqual(dialogMessages, [
			"Local API Reference is unavailable right now.",
			"The library data folder does not exist yet.",
			"Could not open the logs folder.",
			"MCP setup copied to clipboard.",
		]);

		// Remote gateway URL does not stamp local engine cookie onto remote origin.
		const cookiesSet = [];
		const loadedUrls = [];
		const tokenFile = path.join(tmp, "local-token");
		fs.writeFileSync(tokenFile, "secret-local-launch-token\n", "utf8");
		const remoteHelp = createDesktopHelpActions({
			getWindow: () => ({
				webContents: {
					session: {
						cookies: {
							set: async (cookie) => cookiesSet.push(cookie),
						},
					},
				},
				loadURL: async (url) => loadedUrls.push(url),
			}),
			getEngine: () => ({
				ready: () => ({ url: "http://127.0.0.1:41234", tokenFile }),
			}),
			getAppUrl: () => "https://remote.example.test/photos/",
			getEnv: () => ({}),
		});
		const remoteDocs = await remoteHelp.openLocalApiReference();
		assert.deepEqual(remoteDocs, {
			ok: true,
			url: "https://remote.example.test/photos/api/docs",
		});
		assert.equal(
			cookiesSet.length,
			0,
			"local launch token cookie must never be stamped onto a non-matching remote origin",
		);
		assert.deepEqual(loadedUrls, [
			"https://remote.example.test/photos/api/docs",
		]);

		assert.throws(
			() => runGenerateSurfacesDocs({ outDir: "   " }),
			/--out <folder> is required/,
		);
	} finally {
		fs.rmSync(tmp, { recursive: true, force: true });
	}
});

test("Local API Reference opens in a dedicated reusable secondary window and opens in system browser via one-time auth code", async () => {
	const tmp = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-api-docs-"));
	try {
		const tokenFile = path.join(tmp, "token");
		fs.writeFileSync(tokenFile, "super-secret-launch-token\n", "utf8");
		const createdWindows = [];
		const mainWindowLoads = [];
		const openedExternal = [];
		const fetchCalls = [];
		const cookiesSet = [];

		class FakeBrowserWindow {
			constructor(options) {
				this.options = options;
				this.loadedUrls = [];
				this.focused = 0;
				this.shown = 0;
				this.destroyed = false;
				this.listeners = new Map();
				this.webContents = {
					session: {
						cookies: {
							set: async (cookie) => cookiesSet.push(cookie),
						},
					},
					on() {},
					setWindowOpenHandler() {},
				};
				createdWindows.push(this);
			}
			on(event, fn) {
				this.listeners.set(event, fn);
			}
			isDestroyed() {
				return this.destroyed;
			}
			isMinimized() {
				return false;
			}
			show() {
				this.shown += 1;
			}
			focus() {
				this.focused += 1;
			}
			async loadURL(url) {
				this.loadedUrls.push(url);
			}
			close() {
				this.destroyed = true;
				this.listeners.get("closed")?.();
			}
		}

		const help = createDesktopHelpActions({
			getWindow: () => ({
				loadURL: async (url) => mainWindowLoads.push(url),
			}),
			getEngine: () => ({
				httpUrl: "http://127.0.0.1:43123",
				tlsUrl: "https://127.0.0.1:43124",
				ready: {
					url: "http://127.0.0.1:43123",
					tlsUrl: "https://127.0.0.1:43124",
					tokenFile,
				},
			}),
			getAppUrl: () => "https://127.0.0.1:43124/",
			getEnv: () => ({}),
			BrowserWindow: FakeBrowserWindow,
			fetchImpl: async (url, init) => {
				fetchCalls.push({ url: String(url), init });
				return {
					ok: true,
					status: 200,
					text: async () => JSON.stringify({ code: "one-time-code-77" }),
				};
			},
			shell: {
				openExternal: async (url) => openedExternal.push(url),
			},
		});

		// 1. Secondary window creation: main Photos window is never replaced, docs window is strictly sandboxed without preload.
		const first = await help.openLocalApiReference();
		assert.deepEqual(first, {
			ok: true,
			url: "https://127.0.0.1:43124/api/docs",
			mode: "window",
			reused: false,
		});
		assert.equal(mainWindowLoads.length, 0, "main Photos window must stay on Photos");
		assert.equal(createdWindows.length, 1);
		assert.equal(createdWindows[0].options.webPreferences.sandbox, true);
		assert.equal(createdWindows[0].options.webPreferences.contextIsolation, true);
		assert.equal(createdWindows[0].options.webPreferences.nodeIntegration, false);
		assert.equal("preload" in createdWindows[0].options.webPreferences, false);
		assert.deepEqual(createdWindows[0].loadedUrls, ["https://127.0.0.1:43124/api/docs"]);
		assert.ok(cookiesSet.length >= 1, "local engine cookie is set on secondary window session");

		// 2. Second click reuses and focuses the existing docs window instead of spawning a duplicate.
		const second = await help.openLocalApiReference();
		assert.deepEqual(second, {
			ok: true,
			url: "https://127.0.0.1:43124/api/docs",
			mode: "window",
			reused: true,
		});
		assert.equal(createdWindows.length, 1);
		assert.equal(createdWindows[0].focused, 1);

		// 3. closeLocalApiReference closes the secondary window and clears the cached reference so the next open creates a fresh window.
		help.closeLocalApiReference();
		assert.equal(createdWindows[0].destroyed, true, "closeLocalApiReference must close the open secondary docs window");
		const third = await help.openLocalApiReference();
		assert.equal(third.ok, true);
		assert.equal(third.reused, false);
		assert.equal(createdWindows.length, 2);

		// 3b. Missing local launch token fails closed instead of opening an unauthenticated browser URL.
		const unauthOpened = [];
		const noTokenHelp = createDesktopHelpActions({
			getEngine: () => ({ httpUrl: "http://127.0.0.1:43123" }),
			getAppUrl: () => "http://127.0.0.1:43123/",
			getEnv: () => ({}),
			shell: { openExternal: async (url) => unauthOpened.push(url) },
		});
		const noTokenResult = await noTokenHelp.openLocalApiReferenceInBrowser();
		assert.deepEqual(noTokenResult, { ok: false, reason: "missing_launch_token" });
		assert.equal(unauthOpened.length, 0, "must not open unauthenticated /api/docs in system browser");

		// 4. Open in browser exchanges bearer token via POST /api/v1/auth/code and opens loopback HTTP /auth?code=...&next=api/docs.
		const browser = await help.openLocalApiReferenceInBrowser();
		assert.deepEqual(browser, {
			ok: true,
			url: "http://127.0.0.1:43123/auth?code=one-time-code-77&next=api/docs",
			mode: "browser",
		});
		assert.equal(fetchCalls.length, 1);
		assert.equal(fetchCalls[0].url, "http://127.0.0.1:43123/api/v1/auth/code");
		assert.equal(fetchCalls[0].init.method, "POST");
		assert.equal(fetchCalls[0].init.headers.Authorization, "Bearer super-secret-launch-token");
		assert.deepEqual(openedExternal, [
			"http://127.0.0.1:43123/auth?code=one-time-code-77&next=api/docs",
		]);
		assert.equal(
			openedExternal[0].includes("super-secret-launch-token"),
			false,
			"bearer token must never appear in browser URL",
		);

		// 5. Remote gateway mode opens /photos/api/docs directly without touching local token.
		const remoteExternal = [];
		const remoteHelp = createDesktopHelpActions({
			getAppUrl: () => "https://remote.example.test/photos/",
			getEnv: () => ({}),
			shell: { openExternal: async (url) => remoteExternal.push(url) },
		});
		const remoteBrowser = await remoteHelp.openLocalApiReferenceInBrowser();
		assert.deepEqual(remoteBrowser, {
			ok: true,
			url: "https://remote.example.test/photos/api/docs",
			mode: "browser",
		});
		assert.deepEqual(remoteExternal, ["https://remote.example.test/photos/api/docs"]);
	} finally {
		fs.rmSync(tmp, { recursive: true, force: true });
	}
});
