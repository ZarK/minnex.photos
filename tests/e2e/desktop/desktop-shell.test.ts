import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { EventEmitter } from "node:events";
import {
	existsSync,
	mkdirSync,
	mkdtempSync,
	readFileSync,
	rmSync,
	writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { PassThrough } from "node:stream";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import vm from "node:vm";

import {
	buildDesktopMcpSetupSnippet,
	clearPhotosDataLocation,
	createApplicationMenuTemplate,
	createDesktopHelpActions,
	createElectronWindowOptions,
	createMissingDataFolder,
	launchElectronDesktop,
	locationsFilePath,
	parseDataFolderLine,
	parseReadyLine,
	parseStartupStepLine,
	resolveEngineLaunchSpec,
	resolvePackagedSidecarBinary,
	shouldStartLocalEngine,
	startPagePath,
	terminateChildProcessTree,
	waitForEngine,
} from "../../../apps/desktop/src/main/desktop-main.mjs";
import {
	SERVICES_BUNDLE_FORMAT,
	SERVICES_MARKER,
	SERVICE_MANIFEST_FORMAT,
	uninstallCarriedServices,
} from "../../../apps/desktop/src/main/services-install.mjs";
import { remoteDebuggingArgs } from "../../../apps/desktop/scripts/launch.mjs";
import { runApp, sidecarProjectPath } from "../../../scripts/run-app.mjs";
import {
	resolveBuiltSidecar,
	runSidecarLaunch,
} from "../../../scripts/sidecar/run-sidecar-launch.mjs";

const repositoryRoot = resolve(
	dirname(fileURLToPath(import.meta.url)),
	"..",
	"..",
	"..",
);
const engineUrl = "http://127.0.0.1:44741";
const appUrl = `${engineUrl}/`;
const retryUrl = `${pathToFileURL(startPagePath()).href}?action=retry`;
const createEmptyUrl = `${pathToFileURL(startPagePath()).href}?action=create-empty-library`;
const useDefaultUrl = `${pathToFileURL(startPagePath()).href}?action=use-default-library`;

type Query = Record<string, string>;
type Request = {
	readonly method: string;
	readonly path: string;
	readonly url: string;
	readonly cookie: string | null;
};
type FetchInit = {
	readonly method?: string;
	readonly signal?: AbortSignal;
	readonly headers?: Record<string, string>;
};

function answer(status: number, body: string, type = "application/json") {
	return {
		ok: status >= 200 && status < 300,
		status,
		statusText: status === 200 ? "OK" : "Error",
		headers: new Headers({ "content-type": type }),
		async text() {
			return body;
		},
	};
}

/** An engine at the default address: whether it answers, whether it is ready, whether it serves the app. */
function fakeEngine(state: {
	up: boolean;
	serves?: boolean;
	libraryError?: string;
	onShutdown?: () => void;
}) {
	const requests: Request[] = [];
	const fetchImpl = async (input: URL | string, init: FetchInit = {}) => {
		const url = new URL(String(input));
		requests.push({
			method: init.method ?? "GET",
			path: url.pathname,
			url: url.toString(),
			cookie: init.headers?.Cookie ?? null,
		});
		if (!state.up) {
			// As fetch fails: why is only in its cause.
			throw new TypeError("fetch failed", {
				cause: new Error(`connect ECONNREFUSED ${url.host}`),
			});
		}
		if (url.pathname === "/api/app/ready") {
			return state.libraryError === undefined
				? answer(200, JSON.stringify({ ready: true, status: "ready" }))
				: answer(
						503,
						JSON.stringify({
							ready: false,
							status: "not_ready",
							database: { ready: false, error: state.libraryError },
						}),
					);
		}
		if (url.pathname === "/api/app/runtime/shutdown") {
			state.onShutdown?.();
			return answer(200, JSON.stringify({ accepted: true }));
		}
		if (url.pathname === "/" && state.serves !== false) {
			return answer(
				200,
				"<!doctype html><title>Minnex.Photos</title>",
				"text/html; charset=utf-8",
			);
		}
		return answer(404, JSON.stringify({ error: { code: "not_found" } }));
	};
	return { state, requests, fetchImpl };
}

/** An Electron with one window that remembers what it showed. */
function fakeElectron({
	whenReady = async () => {},
	failAppLoad = false,
} = {}) {
	const shown = {
		pages: [] as Query[],
		appUrls: [] as string[],
		cookies: [] as { name: string; value: string }[],
		windowOptions: undefined as unknown,
		menu: undefined as unknown,
	};
	const appHandlers = new Map<
		string,
		(event?: { preventDefault(): void }) => void
	>();
	const navigateHandlers: ((
		event: { preventDefault(): void },
		url: string,
	) => void)[] = [];
	let quits = 0;
	let showing = "";
	const electron = {
		app: {
			whenReady,
			on(
				eventName: string,
				handler: (event?: { preventDefault(): void }) => void,
			) {
				appHandlers.set(eventName, handler);
			},
			quit() {
				quits += 1;
			},
		},
		BrowserWindow: class {
			readonly webContents = {
				session: {
					cookies: {
						async set(cookie: { name: string; value: string }) {
							shown.cookies.push({ name: cookie.name, value: cookie.value });
						},
					},
				},
				on(
					eventName: string,
					handler: (event: { preventDefault(): void }, url: string) => void,
				) {
					if (eventName === "will-navigate") {
						navigateHandlers.push(handler);
					}
				},
				setWindowOpenHandler() {},
				getURL: () => showing,
			};
			constructor(options: unknown) {
				shown.windowOptions = options;
			}
			on() {}
			async loadFile(path: string, options?: { query?: Query }) {
				assert.equal(path, startPagePath());
				shown.pages.push(options?.query ?? {});
				showing = `${pathToFileURL(path).href}?${new URLSearchParams(options?.query).toString()}`;
			}
			async loadURL(url: string) {
				if (failAppLoad) {
					throw new Error(
						"ERR_CONNECTION_RESET (-101) loading 'http://127.0.0.1:44741/'",
					);
				}
				shown.appUrls.push(url);
				showing = url;
			}
			show() {}
			focus() {}
		},
		Menu: {
			buildFromTemplate(template: readonly unknown[]) {
				return { template };
			},
			setApplicationMenu(menu: unknown) {
				shown.menu = menu;
			},
		},
	};
	return {
		electron,
		shown,
		appHandlers,
		get quits() {
			return quits;
		},
		navigate(url: string) {
			let prevented = false;
			for (const handler of navigateHandlers) {
				handler(
					{
						preventDefault() {
							prevented = true;
						},
					},
					url,
				);
			}
			return prevented;
		},
	};
}

/** An engine process the desktop starts: it writes to stdout/stderr and exits when told to. */
function fakeEngineProcess() {
	const stdout = Object.assign(new EventEmitter(), {
		encodings: [] as string[],
		setEncoding(encoding: string) {
			stdout.encodings.push(encoding);
		},
	});
	const child = Object.assign(new EventEmitter(), {
		stdout,
		stderr: Object.assign(new EventEmitter(), { setEncoding() {} }),
		kills: 0,
		kill() {
			child.kills += 1;
		},
	});
	return child;
}

function createTempTokenFile(
	token = "test-launch-token-1234567890abcdef",
	folderName = "minnex-desktop-token-",
) {
	const dir = mkdtempSync(join(tmpdir(), folderName));
	const tokenFile = join(dir, "token");
	writeFileSync(tokenFile, token, "utf-8");
	return {
		token,
		tokenFile,
		cleanup() {
			rmSync(dir, { recursive: true, force: true });
		},
	};
}

function emitReadyLine(
	child: ReturnType<typeof fakeEngineProcess>,
	url: string,
	tokenFile: string,
) {
	queueMicrotask(() => {
		child.stdout.emit(
			"data",
			`MINNEX_READY ${JSON.stringify({ app: "photos", url, tokenFile })}\n`,
		);
	});
}

async function eventually(
	check: () => boolean,
	what: string,
	timeoutMs = 5_000,
) {
	const deadline = Date.now() + timeoutMs;
	while (!check()) {
		if (Date.now() > deadline) {
			throw new Error(`Timed out waiting until ${what}.`);
		}
		await new Promise((resolveWait) => setTimeout(resolveWait, 5));
	}
}

test("the window is sandboxed and attaches only the narrow folder-picker preload", () => {
	const options = createElectronWindowOptions();
	assert.equal(options.webPreferences.contextIsolation, true);
	assert.equal(options.webPreferences.nodeIntegration, false);
	assert.equal(options.webPreferences.sandbox, true);
	assert.match(options.webPreferences.preload ?? "", /shell-preload\.cjs$/);
	assert.equal(
		options.backgroundColor,
		"#faf8f3",
		"the window opens in the app's paper colour",
	);

	const desktopAppRoot = resolve(repositoryRoot, "apps", "desktop");
	const winOpts = createElectronWindowOptions({
		platform: "win32",
		appRoot: desktopAppRoot,
	});
	const linuxOpts = createElectronWindowOptions({
		platform: "linux",
		appRoot: desktopAppRoot,
	});
	const macOpts = createElectronWindowOptions({
		platform: "darwin",
		appRoot: desktopAppRoot,
	});
	assert.equal(winOpts.icon, join(desktopAppRoot, "icons", "icon.ico"));
	assert.equal(winOpts.autoHideMenuBar, true);
	assert.equal(linuxOpts.icon, join(desktopAppRoot, "icons", "icon.png"));
	assert.equal(linuxOpts.autoHideMenuBar, true);
	assert.equal(macOpts.icon, undefined);
	assert.equal(macOpts.autoHideMenuBar, undefined);
	assert.equal(
		createElectronWindowOptions({
			platform: "win32",
			appRoot: desktopAppRoot,
			existsSyncImpl: () => false,
		}).icon,
		undefined,
	);
});

test("the desktop starts the engine with the caller's profile and network switch, waits on the start page, and opens the app", async () => {
	const { token, tokenFile, cleanup } = createTempTokenFile();
	try {
		const spawned: {
			command: string;
			args: readonly string[];
			options: Record<string, unknown>;
		}[] = [];
		const engine = fakeEngine({ up: true });
		const desktop = fakeElectron();
		const { sidecarProcess } = await launchElectronDesktop({
			electron: desktop.electron as never,
			env: {
				MINNEX_DESKTOP_START_SIDECAR: "1",
				MINNEX_DISABLE_NETWORK: "0",
				MINNEX_SIDECAR_URL: engineUrl,
				MINNEX_PROCESSING_PROFILE: "real",
				MINNEX_NODE_BINARY: "/tmp/node",
			},
			childProcess: {
				spawn(command: string, args: readonly string[], options: unknown) {
					spawned.push({
						command,
						args,
						options: options as Record<string, unknown>,
					});
					const child = fakeEngineProcess();
					emitReadyLine(child, engineUrl, tokenFile);
					return child as never;
				},
			},
			fetchImpl: engine.fetchImpl as never,
		});

		assert.equal(spawned.length, 1);
		assert.equal(spawned[0].command, "/tmp/node");
		assert.deepEqual(spawned[0].args, [
			"scripts/sidecar/run-sidecar-launch.mjs",
		]);
		assert.equal(resolve(String(spawned[0].options.cwd)), repositoryRoot);
		const env = spawned[0].options.env as Record<string, string>;
		assert.equal(env.MINNEX_PROCESSING_PROFILE, "real");
		assert.equal(env.MINNEX_DISABLE_NETWORK, "0");
		assert.equal(env.ORT_DISABLE_TELEMETRY, "1");
		assert.equal(spawned[0].options.windowsHide, true);
		assert.ok(sidecarProcess);
		assert.deepEqual(desktop.shown.pages, [{ state: "starting", engine: "" }]);
		assert.deepEqual(desktop.shown.cookies, [
			{ name: "minnex_photos_token", value: token },
		]);
		assert.deepEqual(desktop.shown.appUrls, [appUrl]);
		const stripMenuHandlers = (items: readonly unknown[]): unknown[] =>
			items.map((raw) => {
				const item = raw as Record<string, unknown>;
				const copy: Record<string, unknown> = {};
				for (const [k, v] of Object.entries(item)) {
					if (k === "click") continue;
					copy[k] = k === "submenu" && Array.isArray(v) ? stripMenuHandlers(v) : v;
				}
				return copy;
			});
		assert.deepEqual(
			stripMenuHandlers(
				(desktop.shown.menu as { template: readonly unknown[] }).template,
			),
			stripMenuHandlers(
				createApplicationMenuTemplate({ platform: process.platform }),
			),
		);
		assert.deepEqual(
			engine.requests.map((request) => request.path),
			["/api/app/ready", "/"],
		);
		assert.deepEqual(
			engine.requests.map((request) => request.cookie),
			[`minnex_photos_token=${token}`, `minnex_photos_token=${token}`],
		);
	} finally {
		cleanup();
	}
});

test("an engine that stops before it is ready leaves the window on a page that says why, and Try again starts it again", async () => {
	const { token, tokenFile, cleanup } = createTempTokenFile();
	try {
		const engine = fakeEngine({ up: false });
		const processes: ReturnType<typeof fakeEngineProcess>[] = [];
		const desktop = fakeElectron({
			async whenReady() {
				queueMicrotask(() => {
					processes[0].stderr.emit("data", "Building the engine...\r\n");
					processes[0].stderr.emit(
						"data",
						"The library folder (MINNEX_PHOTOS_HOME) must be outside MINNEX_LIBRARY_SOURCE_ROOT so validation runs never write into source library folders.\n",
					);
					processes[0].emit("exit", 2, null);
				});
			},
		});
		await launchElectronDesktop({
			electron: desktop.electron as never,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1", MINNEX_SIDECAR_URL: engineUrl },
			childProcess: {
				spawn() {
					const child = fakeEngineProcess();
					processes.push(child);
					if (processes.length > 1) {
						emitReadyLine(child, engineUrl, tokenFile);
					}
					return child as never;
				},
			},
			fetchImpl: engine.fetchImpl as never,
		});

		assert.equal(desktop.shown.pages.length, 2);
		assert.equal(desktop.shown.pages[0].state, "starting");
		assert.equal(desktop.shown.pages[1].state, "failed");
		assert.equal(
			desktop.shown.pages[1].reason,
			"The engine stopped before it was ready (exit code 2).",
		);
		assert.equal(
			desktop.shown.pages[1].detail,
			"Building the engine...\nThe library folder (MINNEX_PHOTOS_HOME) must be outside MINNEX_LIBRARY_SOURCE_ROOT so validation runs never write into source library folders.",
		);
		assert.deepEqual(desktop.shown.appUrls, []);

		engine.state.up = true;
		assert.equal(
			desktop.navigate(retryUrl),
			true,
			"the page's Try again does not leave the page",
		);
		await eventually(() => desktop.shown.appUrls.length === 1, "the app opens");
		assert.equal(
			processes.length,
			2,
			"the engine that stopped is started again",
		);
		assert.deepEqual(desktop.shown.pages.at(-1), {
			state: "starting",
			engine: "",
		});
		assert.deepEqual(desktop.shown.cookies, [
			{ name: "minnex_photos_token", value: token },
		]);
		assert.deepEqual(desktop.shown.appUrls, [appUrl]);

		// The app itself cannot ask for the start over: only the start page's Try again does.
		const pagesShown = desktop.shown.pages.length;
		desktop.navigate(retryUrl);
		await new Promise((resolveWait) => setTimeout(resolveWait, 50));
		assert.equal(desktop.shown.pages.length, pagesShown);
		assert.equal(processes.length, 2);
	} finally {
		cleanup();
	}
});

test("an engine that cannot open its library says so at once, and one without the app says that", async () => {
	const libraryError =
		"The library folder (MINNEX_PHOTOS_HOME) must be outside MINNEX_LIBRARY_SOURCE_ROOT so validation runs never write into source library folders.";
	const broken = fakeElectron();
	const startedAt = Date.now();
	await launchElectronDesktop({
		electron: broken.electron as never,
		env: { MINNEX_SIDECAR_URL: engineUrl },
		fetchImpl: fakeEngine({ up: true, libraryError }).fetchImpl as never,
	});
	assert.ok(
		Date.now() - startedAt < 5_000,
		"a library the engine cannot open is not waited for",
	);
	assert.deepEqual(broken.shown.pages.at(-1), {
		state: "failed",
		reason: "The engine could not open the library.",
		detail: libraryError,
	});

	const withoutApp = fakeElectron();
	await launchElectronDesktop({
		electron: withoutApp.electron as never,
		env: { MINNEX_SIDECAR_URL: engineUrl },
		fetchImpl: fakeEngine({ up: true, serves: false }).fetchImpl as never,
	});
	assert.deepEqual(withoutApp.shown.pages.at(-1), {
		state: "failed",
		reason: `The engine at ${engineUrl} answers, but does not serve the app.`,
		detail: "",
	});
	assert.deepEqual(withoutApp.shown.appUrls, []);

	const appFails = fakeElectron({ failAppLoad: true });
	await launchElectronDesktop({
		electron: appFails.electron as never,
		env: { MINNEX_SIDECAR_URL: engineUrl },
		fetchImpl: fakeEngine({ up: true }).fetchImpl as never,
	});
	assert.equal(appFails.shown.pages.at(-1)?.state, "failed");
	assert.equal(
		appFails.shown.pages.at(-1)?.reason,
		`The app at ${appUrl} could not be loaded.`,
	);
	assert.match(
		appFails.shown.pages.at(-1)?.detail ?? "",
		/ERR_CONNECTION_RESET/,
	);
});

test("no engine answering in time is named with its address and why the last request failed", async () => {
	const outcome = await waitForEngine({
		env: { MINNEX_SIDECAR_URL: engineUrl },
		fetchImpl: fakeEngine({ up: false }).fetchImpl as never,
		timeoutMs: 300,
		retryDelayMs: 20,
	});
	assert.deepEqual(outcome, {
		ready: false,
		reason: `No engine answered at ${engineUrl} within 1 second.`,
		detail: "fetch failed: connect ECONNREFUSED 127.0.0.1:44741",
	});
});

/** An engine process the desktop started, as `waitForEngine` sees it: still running until `stop` is called. */
function runningEngine(
	ready: { app: string; url: string; tokenFile: string } | null = null,
) {
	let resolveExit: () => void = () => {};
	const engine = {
		adopted: false,
		ready,
		exit: null as null | {
			code: number | null;
			signal: string | null;
			error?: Error;
		},
		exited: new Promise<void>((resolveWait) => {
			resolveExit = resolveWait;
		}),
		errorOutput: () => "The library database is being opened.",
		stop(code: number) {
			engine.exit = { code, signal: null };
			resolveExit();
		},
	};
	return engine;
}

test("the window waits for an engine it started for as long as its process runs", async () => {
	const { tokenFile, cleanup } = createTempTokenFile();
	try {
		const ready = { app: "photos", url: engineUrl, tokenFile };
		const startedAt = Date.now();
		const notReadyFor = async () =>
			Date.now() - startedAt < 400
				? answer(503, JSON.stringify({ ready: false, status: "not_ready" }))
				: answer(200, JSON.stringify({ ready: true, status: "ready" }));
		const outcome = await waitForEngine({
			env: { MINNEX_SIDECAR_URL: engineUrl },
			fetchImpl: notReadyFor as never,
			engine: runningEngine(ready) as never,
			timeoutMs: 100,
			retryDelayMs: 20,
		});
		assert.deepEqual(outcome, { ready: true });

		const stopping = runningEngine(ready);
		setTimeout(() => stopping.stop(1), 200);
		const stopped = await waitForEngine({
			env: { MINNEX_SIDECAR_URL: engineUrl },
			fetchImpl: (async () =>
				answer(
					503,
					JSON.stringify({ ready: false, status: "not_ready" }),
				)) as never,
			engine: stopping as never,
			timeoutMs: 100,
			retryDelayMs: 20,
		});
		assert.deepEqual(stopped, {
			ready: false,
			reason: "The engine stopped before it was ready (exit code 1).",
			detail: "The library database is being opened.",
		});
	} finally {
		cleanup();
	}
});

test("the desktop stops an engine it started when Electron cannot start", async () => {
	const child = fakeEngineProcess();
	await assert.rejects(
		launchElectronDesktop({
			electron: fakeElectron({
				async whenReady() {
					throw new Error("electron startup failed");
				},
			}).electron as never,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1" },
			childProcess: { spawn: () => child as never },
			fetchImpl: fakeEngine({ up: false }).fetchImpl as never,
		}),
		/electron startup failed/,
	);
	assert.equal(child.kills, 1);
});

test("quitting asks the engine to shut down and quits once it exited", async () => {
	const { tokenFile, cleanup } = createTempTokenFile();
	try {
		const child = fakeEngineProcess();
		const engine = fakeEngine({
			up: true,
			onShutdown: () => setTimeout(() => child.emit("exit", 0, null), 5),
		});
		const desktop = fakeElectron();
		await launchElectronDesktop({
			electron: desktop.electron as never,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1", MINNEX_SIDECAR_URL: engineUrl },
			childProcess: {
				spawn() {
					emitReadyLine(child, engineUrl, tokenFile);
					return child as never;
				},
			},
			fetchImpl: engine.fetchImpl as never,
		});
		let prevented = 0;
		desktop.appHandlers.get("before-quit")?.({
			preventDefault() {
				prevented += 1;
			},
		});
		assert.equal(prevented, 1, "the first quit waits for the engine");
		await eventually(() => desktop.quits === 1, "the desktop quits");
		assert.ok(
			engine.requests.some(
				(request) =>
					request.method === "POST" &&
					request.path === "/api/app/runtime/shutdown",
			),
		);
		assert.equal(child.kills, 1);
		desktop.appHandlers.get("before-quit")?.({
			preventDefault() {
				prevented += 1;
			},
		});
		assert.equal(prevented, 1, "the second quit goes through");
	} finally {
		cleanup();
	}
});

test("application menu includes Edit, View, Window, and Help actions across darwin, win32, and linux", async () => {
	const invoked: string[] = [];
	const actions = {
		openLocalApiReference: () => invoked.push("api"),
		openLocalApiReferenceInBrowser: () => invoked.push("api-browser"),
		copyMcpSetup: () => invoked.push("mcp"),
		openDataFolder: () => invoked.push("data"),
		openLogsFolder: () => invoked.push("logs"),
		openThirdPartyNotices: () => invoked.push("notices"),
	};

	for (const platform of ["darwin", "win32", "linux"] as const) {
		const menu = createApplicationMenuTemplate({ platform, actions });
		if (platform === "darwin") {
			assert.equal(menu[0]?.role, "appMenu");
		} else {
			assert.equal(menu[0]?.label, "File");
			assert.deepEqual(menu[0]?.submenu, [{ role: "quit" }]);
		}

		const labels = menu.slice(1).map((item) => item.label);
		assert.deepEqual(labels, ["Edit", "View", "Window", "Help"]);

		const editRoles = (menu[1]?.submenu ?? [])
			.filter((item) => item.role)
			.map((item) => item.role);
		assert.deepEqual(editRoles, [
			"undo",
			"redo",
			"cut",
			"copy",
			"paste",
			"selectAll",
		]);

		const viewRoles = (menu[2]?.submenu ?? [])
			.filter((item) => item.role)
			.map((item) => item.role);
		assert.deepEqual(viewRoles, [
			"reload",
			"forceReload",
			"toggleDevTools",
			"resetZoom",
			"zoomIn",
			"zoomOut",
			"togglefullscreen",
		]);

		const helpItems = (menu[4]?.submenu ?? []).filter((item) => item.label);
		assert.deepEqual(
			helpItems.map((item) => item.label),
			[
				"Local API Reference",
				"Open API Reference in Browser",
				"Copy MCP Setup",
				"Open Data Folder",
				"Open Logs Folder",
				"Third-Party Notices",
			],
		);
		invoked.length = 0;
		for (const item of helpItems) {
			item.click?.();
		}
		assert.deepEqual(invoked, [
			"api",
			"api-browser",
			"mcp",
			"data",
			"logs",
			"notices",
		]);
	}

	// Verify createDesktopHelpActions positive + negative failure behavior.
	const tempRoot = mkdtempSync(join(tmpdir(), "minnex-desktop-help-"));
	try {
		const dataDir = join(tempRoot, "PhotosData");
		const localRoot = join(tempRoot, "LocalRoot");
		mkdirSync(dataDir, { recursive: true });
		const loadedUrls: string[] = [];
		const openedPaths: string[] = [];
		let copiedText = "";

		const help = createDesktopHelpActions({
			getWindow: () => ({
				async loadFile() {},
				async loadURL(url: string) {
					loadedUrls.push(url);
				},
			}),
			getAppUrl: () => "http://127.0.0.1:44741/",
			getEnv: () => ({
				MINNEX_PHOTOS_HOME: dataDir,
				MINNEX_LOCAL_ROOT: localRoot,
			}),
			platform: "win32",
			resourcesDir: join(tempRoot, "resources"),
			existsSyncImpl: (p: string) =>
				p === join(tempRoot, "resources", "sidecar", "minnex-photos.exe") ||
				existsSync(p),
			clipboard: {
				writeText(text: string) {
					copiedText = text;
				},
			},
			shell: {
				async openPath(p: string) {
					openedPaths.push(p);
					return "";
				},
			},
		});

		const apiRes = await help.openLocalApiReference();
		assert.equal(apiRes.ok, true);
		assert.equal(loadedUrls.at(-1), "http://127.0.0.1:44741/api/docs");

		const noticesRes = await help.openThirdPartyNotices();
		assert.equal(noticesRes.ok, true);
		assert.equal(
			loadedUrls.at(-1),
			"http://127.0.0.1:44741/settings?part=about&notices=1",
		);

		const mcpRes = help.copyMcpSetup();
		assert.equal(mcpRes.ok, true);
		assert.deepEqual(JSON.parse(copiedText), {
			mcpServers: {
				"minnex-photos": {
					command: join(tempRoot, "resources", "sidecar", "minnex-photos.exe"),
					args: ["mcp"],
				},
			},
		});

		const dataRes = await help.openDataFolder();
		assert.equal(dataRes.ok, true);
		assert.equal(openedPaths.at(-1), dataDir);

		const logsRes = await help.openLogsFolder();
		assert.equal(logsRes.ok, true);
		assert.equal(openedPaths.at(-1), join(localRoot, "Photos", "Logs"));
		assert.equal(existsSync(join(localRoot, "Photos", "Logs")), true);

		// Negative cases: unavailable engine, missing data folder, and shell.openPath error string.
		const failingHelp = createDesktopHelpActions({
			getWindow: () => null,
			getAppUrl: () => null,
			getEnv: () => ({
				MINNEX_SIDECAR_URL: "http://127.0.0.1:0",
				MINNEX_PHOTOS_HOME: join(tempRoot, "MissingPhotosData"),
				MINNEX_LOCAL_ROOT: localRoot,
			}),
			platform: "linux",
			clipboard: null,
			shell: {
				async openPath() {
					return "No file manager registered";
				},
			},
		});
		assert.deepEqual(await failingHelp.openLocalApiReference(), {
			ok: false,
			reason: "engine_unavailable",
		});
		assert.equal(failingHelp.copyMcpSetup().ok, false);
		assert.equal((await failingHelp.openDataFolder()).reason, "folder_missing");
		assert.equal(
			(await failingHelp.openLogsFolder()).reason,
			"No file manager registered",
		);
		assert.equal(
			JSON.parse(
				buildDesktopMcpSetupSnippet({
					env: { MINNEX_APPS_DIR: join(tempRoot, "EmptyApps") },
					resourcesDir: null,
				}),
			).mcpServers["minnex-photos"].command,
			"minnex-photos",
		);
	} finally {
		rmSync(tempRoot, { recursive: true, force: true });
	}
});

test("the start page wears the app's own tokens and fonts", () => {
	const page = readFileSync(startPagePath(), "utf-8");
	const stylesheet = /<link rel="stylesheet" href="([^"]+)">/.exec(page)?.[1];
	assert.ok(stylesheet, "the start page links a stylesheet");
	const tokens = resolve(dirname(startPagePath()), stylesheet);
	assert.equal(
		tokens,
		resolve(repositoryRoot, "apps", "web", "src", "ui", "tokens.css"),
	);
	for (const font of readFileSync(tokens, "utf-8").matchAll(
		/url\(\.\/([^)]+)\)/g,
	)) {
		assert.ok(
			existsSync(resolve(dirname(tokens), font[1])),
			`${font[1]} is there for the start page`,
		);
	}
	assert.match(page, /Try again/);
	assert.match(page, /Start with a new empty library in default folder/);
	assert.match(page, /Create empty library here/);
	assert.match(page, /Library folder not found/);
	assert.match(page, /dataFolderCode/);
	assert.match(page, /\?action=create-empty-library/);
	assert.match(page, /\?action=use-default-library/);

	// Execute start.html's inline script against a minimal DOM to verify calm recovery copy and buttons.
	const scriptMatch = /<script>([\s\S]*?)<\/script>/.exec(page);
	assert.ok(scriptMatch, "start.html should contain its inline script");
	const runStartPage = (search: string) => {
		const listeners = new Map<string, Map<string, () => void>>();
		const makeEl = (selector: string) => {
			const el = {
				hidden: false,
				disabled: false,
				textContent: "",
				focused: false,
				focus() {
					el.focused = true;
				},
				addEventListener(type: string, fn: () => void) {
					let map = listeners.get(selector);
					if (!map) {
						map = new Map();
						listeners.set(selector, map);
					}
					map.set(type, fn);
				},
			};
			return el;
		};
		const els = new Map<string, ReturnType<typeof makeEl>>(
			[
				".starting",
				".failed",
				".failed-title",
				".engine",
				".reason",
				".folder-path",
				".detail",
				".again",
				".use-default",
				".start-empty",
			].map((s) => [s, makeEl(s)]),
		);
		const body = { dataset: {} as Record<string, string> };
		const location = { search };
		vm.runInNewContext(scriptMatch[1], {
			URLSearchParams,
			location,
			document: {
				body,
				querySelector: (selector: string) => els.get(selector) ?? null,
			},
		});
		return { els, listeners, location, body };
	};

	const missingDom = runStartPage(
		"?state=failed&reason=Missing+folder&dataFolderCode=missing&dataFolderPath=%2Fext%2FPhotos&detail=exit+code+2",
	);
	assert.equal(missingDom.body.dataset.state, "recovery");
	assert.equal(
		missingDom.els.get(".failed-title")?.textContent,
		"Library folder not found",
	);
	assert.equal(missingDom.els.get(".folder-path")?.hidden, false);
	assert.equal(missingDom.els.get(".folder-path")?.textContent, "/ext/Photos");
	assert.equal(
		missingDom.els.get(".detail")?.hidden,
		true,
		"calm recovery hides raw technical detail",
	);
	assert.equal(
		missingDom.els.get(".use-default")?.hidden,
		false,
		"missing custom folder shows default-folder recovery button",
	);
	assert.equal(
		missingDom.els.get(".start-empty")?.hidden,
		false,
		"missing custom folder shows create-here button",
	);
	missingDom.listeners.get(".start-empty")?.get("click")?.();
	assert.equal(missingDom.location.search, "?action=create-empty-library");
	assert.equal(missingDom.els.get(".again")?.disabled, true);
	assert.equal(missingDom.els.get(".use-default")?.disabled, true);
	assert.equal(missingDom.els.get(".start-empty")?.disabled, true);

	const notFolderDom = runStartPage(
		"?state=failed&reason=File+at+path&dataFolderCode=not-a-folder&dataFolderPath=%2Fext%2FPhotos",
	);
	assert.equal(notFolderDom.body.dataset.state, "recovery");
	assert.equal(
		notFolderDom.els.get(".failed-title")?.textContent,
		"Library folder not found",
	);
	assert.equal(
		notFolderDom.els.get(".use-default")?.hidden,
		false,
		"not-a-folder shows default-folder recovery button",
	);
	assert.equal(
		notFolderDom.els.get(".start-empty")?.hidden,
		true,
		"not-a-folder hides create-here button",
	);
	notFolderDom.listeners.get(".use-default")?.get("click")?.();
	assert.equal(notFolderDom.location.search, "?action=use-default-library");

	const otherFailureDom = runStartPage(
		"?state=failed&reason=OtherFailure&detail=stderr+line",
	);
	assert.equal(otherFailureDom.body.dataset.state, "failed");
	assert.equal(
		otherFailureDom.els.get(".failed-title")?.textContent,
		"Minnex.Photos could not start",
	);
	assert.equal(otherFailureDom.els.get(".detail")?.hidden, false);
	assert.equal(
		otherFailureDom.els.get(".use-default")?.hidden,
		true,
		"ordinary failures hide default-folder recovery button",
	);
	assert.equal(
		otherFailureDom.els.get(".start-empty")?.hidden,
		true,
		"ordinary failures hide create-here button",
	);
});

test("parseDataFolderLine parses valid missing and not-a-folder lines and rejects malformed or unsafe paths", () => {
	const abs = resolve(tmpdir(), "minnex-photos-sample");
	assert.deepEqual(
		parseDataFolderLine(
			`MINNEX_DATA_FOLDER ${JSON.stringify({ code: "missing", folder: abs })}`,
		),
		{ code: "missing", folder: abs },
	);
	assert.deepEqual(
		parseDataFolderLine(
			`MINNEX_DATA_FOLDER ${JSON.stringify({ code: "not-a-folder", folder: abs })}`,
		),
		{ code: "not-a-folder", folder: abs },
	);
	for (const bad of [
		"MINNEX_DATA_FOLDER not-json",
		`MINNEX_DATA_FOLDER ${JSON.stringify({ code: "locked", folder: abs })}`,
		`MINNEX_DATA_FOLDER ${JSON.stringify({ code: "missing", folder: "" })}`,
		`MINNEX_DATA_FOLDER ${JSON.stringify({ code: "missing", folder: "relative/photos" })}`,
		`MINNEX_DATA_FOLDER ${JSON.stringify({ code: "missing", folder: `${abs}/../escape` })}`,
		`MINNEX_DATA_FOLDER ${JSON.stringify({ code: "missing", folder: `${abs}\0bad` })}`,
		"OTHER_PREFIX {}",
	]) {
		assert.equal(parseDataFolderLine(bad), null, `must reject: ${bad}`);
	}
});

test("missing data folder offers Start with a new empty library, creates only the engine-named folder on choice, and ignores other failures", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-desktop-missing-"));
	const missingFolder = join(scratch, "Photos");
	const forgedFolder = join(scratch, "ForgedOther");
	const tokenFile = join(scratch, "token");
	writeFileSync(tokenFile, "missing-folder-test-token", "utf-8");
	try {
		const engine = fakeEngine({ up: false });
		const processes: ReturnType<typeof fakeEngineProcess>[] = [];
		const desktop = fakeElectron({
			async whenReady() {
				queueMicrotask(() => {
					processes[0].stderr.emit(
						"data",
						`The Photos data folder ${missingFolder} is missing.\nMINNEX_DATA_FOLDER ${JSON.stringify({ code: "missing", folder: missingFolder })}\n`,
					);
					processes[0].emit("exit", 2, null);
				});
			},
		});
		await launchElectronDesktop({
			electron: desktop.electron as never,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1", MINNEX_SIDECAR_URL: engineUrl },
			childProcess: {
				spawn() {
					const child = fakeEngineProcess();
					processes.push(child);
					if (processes.length > 1) {
						emitReadyLine(child, engineUrl, tokenFile);
					}
					return child as never;
				},
			},
			fetchImpl: engine.fetchImpl as never,
		});

		const failedPage = desktop.shown.pages.at(-1);
		assert.equal(failedPage?.state, "failed");
		assert.equal(failedPage?.dataFolderCode, "missing");
		assert.equal(failedPage?.dataFolderPath, missingFolder);
		assert.doesNotMatch(
			failedPage?.reason ?? "",
			/exit code 2/i,
			"missing custom folder reason must not show exit code jargon",
		);
		assert.equal(
			failedPage?.detail,
			`The Photos data folder ${missingFolder} is missing.`,
		);
		assert.equal(
			existsSync(missingFolder),
			false,
			"no folder is made before the user chooses",
		);

		// Clicking Start with a new empty library creates ONLY the engine-named folder (never a forged query param) and restarts the engine.
		engine.state.up = true;
		assert.equal(
			desktop.navigate(
				`${createEmptyUrl}&folder=${encodeURIComponent(forgedFolder)}`,
			),
			true,
			"start-empty navigation is handled by the desktop main process",
		);
		await eventually(
			() => desktop.shown.appUrls.length === 1,
			"the app opens after creating the missing folder",
		);
		assert.equal(
			existsSync(missingFolder),
			true,
			"the engine-named missing folder was created",
		);
		assert.equal(
			existsSync(forgedFolder),
			false,
			"no forged path can be created",
		);
		assert.equal(
			processes.length,
			2,
			"the engine restarts after creating the folder",
		);

		// createMissingDataFolder makes nothing when the folder (or a file) already exists, and rejects unsafe paths.
		assert.equal(createMissingDataFolder(missingFolder), false);
		const filePath = join(scratch, "existing-file");
		writeFileSync(filePath, "keep");
		assert.equal(createMissingDataFolder(filePath), false);
		assert.equal(readFileSync(filePath, "utf-8"), "keep");
		assert.throws(() => createMissingDataFolder("relative/path"));
		assert.throws(() => createMissingDataFolder(`${scratch}/../escape`));

		// For not-a-folder, the start page does not receive code "missing" and create-empty-library is ignored.
		const notFolderEngine = fakeEngine({ up: false });
		const notFolderProcs: ReturnType<typeof fakeEngineProcess>[] = [];
		const notFolderDesktop = fakeElectron({
			async whenReady() {
				queueMicrotask(() => {
					notFolderProcs[0].stderr.emit(
						"data",
						`The Photos data folder ${filePath} is a file, not a folder.\nMINNEX_DATA_FOLDER ${JSON.stringify({ code: "not-a-folder", folder: filePath })}\n`,
					);
					notFolderProcs[0].emit("exit", 2, null);
				});
			},
		});
		await launchElectronDesktop({
			electron: notFolderDesktop.electron as never,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1", MINNEX_SIDECAR_URL: engineUrl },
			childProcess: {
				spawn() {
					const child = fakeEngineProcess();
					notFolderProcs.push(child);
					return child as never;
				},
			},
			fetchImpl: notFolderEngine.fetchImpl as never,
		});
		assert.equal(
			notFolderDesktop.shown.pages.at(-1)?.dataFolderCode,
			"not-a-folder",
		);
		notFolderDesktop.navigate(createEmptyUrl);
		await new Promise((resolveWait) => setTimeout(resolveWait, 40));
		assert.equal(
			notFolderProcs.length,
			1,
			"not-a-folder must not restart or create anything on create-empty-library",
		);
	} finally {
		rmSync(scratch, { recursive: true, force: true });
	}
});

test("real sidecar deleting MINNEX_HOME Photos starts fresh cleanly while missing custom folder uses calm recovery", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-desktop-e2e-missing-"));
	const minnexHome = join(scratch, "minnex-home");
	const photosFolder = join(minnexHome, "Photos");
	const customPhotosFolder = join(scratch, "unplugged-drive", "Photos");
	const localRoot = join(scratch, "local-root");
	const localAppData = join(scratch, "local");
	const xdgState = join(scratch, "state");
	const xdgCache = join(scratch, "cache");
	const xdgConfig = join(scratch, "config");
	const packsDir = join(scratch, "packs");
	const homeDir = join(scratch, "home");
	mkdirSync(homeDir, { recursive: true });

	const sidecarDll = resolve(
		repositoryRoot,
		"sidecar",
		"Minnex.Photos.Sidecar",
		"bin",
		"Debug",
		"net10.0",
		"minnex-photos.dll",
	);
	assert.equal(
		existsSync(sidecarDll),
		true,
		"built sidecar binary must exist before running desktop E2E",
	);
	const baseEnv: Record<string, string | undefined> = Object.fromEntries(
		Object.entries({
			...process.env,
			MINNEX_DESKTOP_START_SIDECAR: "1",
			MINNEX_SIDECAR_URL: "http://127.0.0.1:0",
			MINNEX_PROCESSING_PROFILE: "offline-validation",
			MINNEX_DISABLE_NETWORK: "1",
			MINNEX_APP_ROOT: resolve(repositoryRoot, "apps", "web", "src"),
			MINNEX_HOME: minnexHome,
			MINNEX_LOCAL_ROOT: localRoot,
			MINNEX_ARCHIVE_HOME: join(scratch, "archive-home"),
			MINNEX_APPS_DIR: join(scratch, "apps"),
			MINNEX_PACKS_DIR: packsDir,
			LOCALAPPDATA: localAppData,
			XDG_STATE_HOME: xdgState,
			XDG_CACHE_HOME: xdgCache,
			XDG_CONFIG_HOME: xdgConfig,
			HOME: homeDir,
			USERPROFILE: homeDir,
		}).filter(
			([key]) =>
				key !== "MINNEX_PHOTOS_HOME" &&
				key !== "MINNEX_LIBRARY_SOURCE_ROOT",
		),
	);

	const spawnedChildren: ReturnType<typeof spawn>[] = [];
	const spawnSidecar = {
		spawn(
			_command: string,
			_args: readonly string[],
			options: Parameters<typeof spawn>[2],
		) {
			const child = spawn("dotnet", [sidecarDll], options);
			spawnedChildren.push(child);
			return child;
		},
	} as never;
	const stopDesktop = async (desktop: ReturnType<typeof fakeElectron>) => {
		desktop.appHandlers.get("before-quit")?.({ preventDefault() {} });
		await eventually(
			() =>
				spawnedChildren.every(
					(child) => child.exitCode !== null || child.signalCode !== null,
				),
			"all spawned sidecar processes exit",
			15_000,
		).catch(() => {});
		for (const child of spawnedChildren) {
			if (child.exitCode === null && child.signalCode === null) {
				child.kill();
			}
		}
		spawnedChildren.length = 0;
	};

	let activeDesktop: ReturnType<typeof fakeElectron> | null = null;
	try {
		// Step 1: start Photos with a fresh default/MINNEX_HOME library, plant State + Packs markers, then close it.
		const stateDir = join(localRoot, "Photos", "State");
		const detailedMapsDir = join(stateDir, "detailed-maps");
		mkdirSync(detailedMapsDir, { recursive: true });
		mkdirSync(packsDir, { recursive: true });
		writeFileSync(join(stateDir, "weather.sqlite"), "weather-keep", "utf-8");
		writeFileSync(join(detailedMapsDir, "cell.pmtiles"), "maps-keep", "utf-8");
		writeFileSync(join(packsDir, "model.pack"), "pack-keep", "utf-8");

		const initialDesktop = fakeElectron();
		activeDesktop = initialDesktop;
		await launchElectronDesktop({
			electron: initialDesktop.electron as never,
			env: baseEnv,
			childProcess: spawnSidecar,
		});
		assert.equal(
			initialDesktop.shown.appUrls.length,
			1,
			"initial start opens the fresh library",
		);
		assert.equal(
			existsSync(photosFolder),
			true,
			"initial start creates the fresh data folder",
		);
		assert.equal(
			existsSync(join(stateDir, "data-folders.json")),
			false,
			"data-folders.json is never written",
		);
		await stopDesktop(initialDesktop);
		activeDesktop = null;

		// Step 2: delete the default/MINNEX_HOME Photos folder and restart — opens a fresh empty library with zero error screen.
		rmSync(photosFolder, {
			recursive: true,
			force: true,
			maxRetries: 10,
			retryDelay: 100,
		});
		assert.equal(
			existsSync(photosFolder),
			false,
			"deleted data folder is absent before restart",
		);

		const resetDesktop = fakeElectron();
		activeDesktop = resetDesktop;
		await launchElectronDesktop({
			electron: resetDesktop.electron as never,
			env: baseEnv,
			childProcess: spawnSidecar,
		});
		assert.equal(
			resetDesktop.shown.appUrls.length,
			1,
			"restarting after deleting default Photos folder opens a fresh empty library",
		);
		assert.equal(
			resetDesktop.shown.pages.some((p) => p.state === "failed"),
			false,
			"no error screen on default folder reset",
		);
		assert.equal(
			existsSync(join(stateDir, "data-folders.json")),
			false,
			"no data-folders.json after reset",
		);
		assert.equal(
			readFileSync(join(stateDir, "weather.sqlite"), "utf-8"),
			"weather-keep",
			"State weather preserved",
		);
		assert.equal(
			readFileSync(join(detailedMapsDir, "cell.pmtiles"), "utf-8"),
			"maps-keep",
			"State detailed-maps preserved",
		);
		assert.equal(
			readFileSync(join(packsDir, "model.pack"), "utf-8"),
			"pack-keep",
			"Packs preserved",
		);
		await stopDesktop(resetDesktop);
		activeDesktop = null;

		// Step 3: missing custom library folder (MINNEX_PHOTOS_HOME) renders calm recovery without exit code 2,
		// stays absent on Try again, and recovers cleanly on Create empty library here.
		const customEnv = { ...baseEnv, MINNEX_PHOTOS_HOME: customPhotosFolder };
		const desktop = fakeElectron();
		activeDesktop = desktop;
		await launchElectronDesktop({
			electron: desktop.electron as never,
			env: customEnv,
			childProcess: spawnSidecar,
		});

		const firstFailure = desktop.shown.pages.at(-1);
		assert.equal(firstFailure?.state, "failed");
		assert.equal(firstFailure?.dataFolderCode, "missing");
		assert.equal(
			firstFailure?.dataFolderPath?.toLowerCase(),
			customPhotosFolder.toLowerCase(),
		);
		assert.doesNotMatch(
			firstFailure?.reason ?? "",
			/exit code 2|could not start/i,
			"recovery copy has no crash or exit-code jargon",
		);
		assert.equal(
			existsSync(customPhotosFolder),
			false,
			"first failed start must not create the missing custom folder",
		);

		// "Try again" repeats the failure and still creates no folder.
		const pagesBeforeRetry = desktop.shown.pages.length;
		desktop.navigate(retryUrl);
		await eventually(
			() =>
				desktop.shown.pages.length >= pagesBeforeRetry + 2 &&
				desktop.shown.pages.at(-1)?.state === "failed",
			"Try again fails with the same missing custom folder page",
			60_000,
		);
		assert.equal(desktop.shown.pages.at(-1)?.dataFolderCode, "missing");
		assert.equal(
			existsSync(customPhotosFolder),
			false,
			"Try again must not create the missing custom folder",
		);

		// "Create empty library here" creates the folder and opens the empty Library.
		desktop.navigate(createEmptyUrl);
		await eventually(
			() => desktop.shown.appUrls.length === 1,
			"the real sidecar opens the empty library",
			60_000,
		);
		assert.equal(
			existsSync(customPhotosFolder),
			true,
			"the named custom data folder was created",
		);
		assert.equal(
			existsSync(join(customPhotosFolder, "minnex.photos.sqlite")),
			true,
			"the new empty library database was created",
		);

		// Verify the opened Library is empty and Add photos works against the newly created library.
		const openedAppUrl = desktop.shown.appUrls[0];
		const openedOrigin = new URL(openedAppUrl).origin;
		const cookieHeader = desktop.shown.cookies
			.map((c) => `${c.name}=${c.value}`)
			.join("; ");
		const headers: Record<string, string> = {
			"content-type": "application/json",
			origin: openedOrigin,
			referer: openedAppUrl,
			"sec-fetch-site": "same-origin",
		};
		if (cookieHeader.length > 0) {
			headers.cookie = cookieHeader;
		}
		const queryResponse = await fetch(new URL("/api/app/query", openedAppUrl), {
			method: "POST",
			headers,
			body: JSON.stringify({ limit: 10 }),
		});
		assert.equal(queryResponse.status, 200, "empty library query succeeds");
		const queryPayload = (await queryResponse.json()) as {
			items?: unknown[];
			totalCount?: number;
		};
		assert.equal(
			queryPayload.items?.length ?? 0,
			0,
			"newly created library is empty",
		);

		const importSource = join(scratch, "import-source");
		mkdirSync(importSource, { recursive: true });
		const importResponse = await fetch(
			new URL("/api/app/imports", openedAppUrl),
			{
				method: "POST",
				headers,
				body: JSON.stringify({
					folders: [importSource],
					speed: "normal",
					online: false,
				}),
			},
		);
		assert.equal(
			importResponse.status,
			201,
			"Add photos works on the new empty library",
		);
		const importPayload = (await importResponse.json()) as { jobId?: string };
		assert.equal(
			typeof importPayload.jobId,
			"string",
			"Add photos returns an import job id",
		);
		await stopDesktop(desktop);
		activeDesktop = null;

		// Step 4: "Start with a new empty library in default folder" clears custom MINNEX_PHOTOS_HOME and opens
		// a fresh empty library in the scratch MINNEX_HOME default folder while preserving State and Packs.
		const missingCustomForDefault = join(
			scratch,
			"gone-custom-drive",
			"Photos",
		);
		rmSync(photosFolder, {
			recursive: true,
			force: true,
			maxRetries: 10,
			retryDelay: 100,
		});
		const defaultRecoveryEnv: Record<string, string | undefined> = {
			...baseEnv,
			MINNEX_PHOTOS_HOME: missingCustomForDefault,
		};
		const defaultRecoveryDesktop = fakeElectron();
		activeDesktop = defaultRecoveryDesktop;
		await launchElectronDesktop({
			electron: defaultRecoveryDesktop.electron as never,
			env: defaultRecoveryEnv,
			childProcess: spawnSidecar,
		});
		assert.equal(
			defaultRecoveryDesktop.shown.pages.at(-1)?.dataFolderCode,
			"missing",
		);
		defaultRecoveryDesktop.navigate(useDefaultUrl);
		await eventually(
			() => defaultRecoveryDesktop.shown.appUrls.length === 1,
			"default-folder recovery opens fresh default library",
			60_000,
		);
		assert.equal(
			existsSync(missingCustomForDefault),
			false,
			"missing custom folder stays uncreated when choosing default folder",
		);
		assert.equal(
			existsSync(join(photosFolder, "minnex.photos.sqlite")),
			true,
			"default MINNEX_HOME Photos library was created",
		);
		assert.equal(
			readFileSync(join(stateDir, "weather.sqlite"), "utf-8"),
			"weather-keep",
			"State weather preserved after default recovery",
		);
		assert.equal(
			readFileSync(join(detailedMapsDir, "cell.pmtiles"), "utf-8"),
			"maps-keep",
			"State detailed-maps preserved after default recovery",
		);
		assert.equal(
			readFileSync(join(packsDir, "model.pack"), "utf-8"),
			"pack-keep",
			"Packs preserved after default recovery",
		);
	} finally {
		if (activeDesktop) {
			await stopDesktop(activeDesktop);
		}
		rmSync(scratch, {
			recursive: true,
			force: true,
			maxRetries: 10,
			retryDelay: 100,
		});
	}
});

test("use-default-library clears only apps.photos.data in locations.json and drops custom env vars on restart", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-desktop-loc-clear-"));
	const missingLocationsFolder = join(
		scratch,
		"gone-locations-drive",
		"Photos",
	);
	const packsDir = join(scratch, "packs");
	const tokenFile = join(scratch, "token");
	writeFileSync(tokenFile, "loc-clear-test-token", "utf-8");
	try {
		const locEnv: Record<string, string> = {
			MINNEX_DESKTOP_START_SIDECAR: "1",
			MINNEX_SIDECAR_URL: engineUrl,
			MINNEX_PHOTOS_HOME: missingLocationsFolder,
			LOCALAPPDATA: join(scratch, "local"),
			XDG_CONFIG_HOME: join(scratch, "config"),
			HOME: join(scratch, "home"),
			USERPROFILE: join(scratch, "home"),
		};
		const locFile = locationsFilePath({ env: locEnv });
		mkdirSync(dirname(locFile), { recursive: true });
		writeFileSync(
			locFile,
			JSON.stringify(
				{
					format: "minnex.locations/1",
					apps: {
						photos: { data: missingLocationsFolder },
						health: { data: join(scratch, "health-data") },
					},
					packs: packsDir,
				},
				null,
				2,
			),
			"utf-8",
		);
		const engine = fakeEngine({ up: false });
		const spawnedEnvs: Record<string, string | undefined>[] = [];
		const processes: ReturnType<typeof fakeEngineProcess>[] = [];
		const desktop = fakeElectron({
			async whenReady() {
				queueMicrotask(() => {
					processes[0].stderr.emit(
						"data",
						`The Photos data folder ${missingLocationsFolder} is missing.\nMINNEX_DATA_FOLDER ${JSON.stringify({ code: "missing", folder: missingLocationsFolder })}\n`,
					);
					processes[0].emit("exit", 2, null);
				});
			},
		});
		await launchElectronDesktop({
			electron: desktop.electron as never,
			env: locEnv,
			childProcess: {
				spawn(
					_command: string,
					_args: readonly string[],
					options: { env?: Record<string, string | undefined> },
				) {
					spawnedEnvs.push(options.env ?? {});
					const child = fakeEngineProcess();
					processes.push(child);
					if (processes.length > 1) {
						emitReadyLine(child, engineUrl, tokenFile);
					}
					return child as never;
				},
			},
			fetchImpl: engine.fetchImpl as never,
		});
		assert.equal(desktop.shown.pages.at(-1)?.dataFolderCode, "missing");

		engine.state.up = true;
		desktop.navigate(useDefaultUrl);
		await eventually(
			() => desktop.shown.appUrls.length === 1,
			"engine restarts cleanly after clearing locations.json",
		);
		assert.equal(spawnedEnvs.length, 2);
		assert.equal(
			spawnedEnvs[1].MINNEX_PHOTOS_HOME,
			undefined,
			"MINNEX_PHOTOS_HOME is removed on restart",
		);
		const updatedLoc = JSON.parse(readFileSync(locFile, "utf-8")) as {
			apps: Record<string, unknown>;
			packs: string;
		};
		assert.equal(
			"photos" in updatedLoc.apps,
			false,
			"photos custom data location was cleared",
		);
		assert.ok(
			"health" in updatedLoc.apps,
			"unrelated app location in locations.json stays intact",
		);
		assert.equal(
			updatedLoc.packs,
			packsDir,
			"packs path in locations.json stays intact",
		);
	} finally {
		rmSync(scratch, {
			recursive: true,
			force: true,
			maxRetries: 10,
			retryDelay: 100,
		});
	}
});

test("run-app builds the sidecar with inherited stdio before launching Electron and aborts on build failure", () => {
	const calls: {
		command: string;
		args: readonly string[];
		stdio: unknown;
		env: Record<string, string | undefined>;
	}[] = [];
	const okExit = runApp({
		argv: ["--example"],
		env: { TEST_MARKER: "1" },
		cwd: repositoryRoot,
		execPath: "/fake/node",
		spawnSyncImpl: ((
			command: string,
			args: readonly string[],
			options: { stdio?: unknown; env?: Record<string, string | undefined> },
		) => {
			calls.push({
				command,
				args,
				stdio: options.stdio,
				env: options.env ?? {},
			});
			return { status: 0 };
		}) as never,
	});
	assert.equal(okExit, 0);
	assert.equal(calls.length, 2, "runs dotnet build then launches Electron");
	assert.equal(calls[0].command, "dotnet");
	assert.deepEqual(calls[0].args, ["build", sidecarProjectPath, "--nologo"]);
	assert.equal(calls[0].stdio, "inherit");
	assert.equal(calls[1].command, "/fake/node");
	assert.deepEqual(calls[1].args, [
		"apps/desktop/scripts/launch.mjs",
		"--example",
	]);
	assert.equal(calls[1].env.MINNEX_DESKTOP_START_SIDECAR, "1");

	const failCalls: string[] = [];
	const failExit = runApp({
		cwd: repositoryRoot,
		spawnSyncImpl: ((command: string) => {
			failCalls.push(command);
			return { status: 1 };
		}) as never,
	});
	assert.equal(failExit, 1);
	assert.deepEqual(
		failCalls,
		["dotnet"],
		"does not open Electron when sidecar build fails",
	);
});

test("run-sidecar-launch executes compiled binary directly without dotnet run and falls back to dll or one-time build", () => {
	const winExe = resolve(
		repositoryRoot,
		"sidecar",
		"Minnex.Photos.Sidecar",
		"bin",
		"Debug",
		"net10.0",
		"minnex-photos.exe",
	);
	const winDll = resolve(
		repositoryRoot,
		"sidecar",
		"Minnex.Photos.Sidecar",
		"bin",
		"Debug",
		"net10.0",
		"minnex-photos.dll",
	);
	const unixBin = resolve(
		repositoryRoot,
		"sidecar",
		"Minnex.Photos.Sidecar",
		"bin",
		"Debug",
		"net10.0",
		"minnex-photos",
	);

	assert.deepEqual(
		resolveBuiltSidecar({
			cwd: repositoryRoot,
			platform: "win32",
			existsSyncImpl: (p) => p === winExe,
		}),
		{ command: winExe, args: [], kind: "native" },
	);
	assert.deepEqual(
		resolveBuiltSidecar({
			cwd: repositoryRoot,
			platform: "win32",
			existsSyncImpl: (p) => p === winDll,
		}),
		{ command: "dotnet", args: [winDll], kind: "dll" },
	);
	assert.deepEqual(
		resolveBuiltSidecar({
			cwd: repositoryRoot,
			platform: "linux",
			existsSyncImpl: (p) => p === unixBin,
		}),
		{ command: unixBin, args: [], kind: "native" },
	);

	// Direct execution when already built: zero dotnet build and zero dotnet run calls.
	const directCalls: { command: string; args: readonly string[] }[] = [];
	const directCode = runSidecarLaunch({
		argv: ["--runtime-contract"],
		env: {},
		cwd: repositoryRoot,
		platform: "win32",
		existsSyncImpl: (p) => p === winExe,
		spawnSyncImpl: ((command: string, args: readonly string[]) => {
			directCalls.push({ command, args });
			return { status: 0 };
		}) as never,
	});
	assert.equal(directCode, 0);
	assert.deepEqual(directCalls, [
		{ command: winExe, args: ["--runtime-contract"] },
	]);

	// Missing compiled output: builds once then executes binary directly without dotnet run.
	let builtNow = false;
	const coldCalls: { command: string; args: readonly string[] }[] = [];
	const coldCode = runSidecarLaunch({
		argv: ["--runtime-contract"],
		env: {},
		cwd: repositoryRoot,
		platform: "win32",
		existsSyncImpl: (p) => builtNow && p === winExe,
		spawnSyncImpl: ((command: string, args: readonly string[]) => {
			coldCalls.push({ command, args });
			if (command === "dotnet" && args[0] === "build") {
				builtNow = true;
			}
			return { status: 0 };
		}) as never,
	});
	assert.equal(coldCode, 0);
	assert.equal(coldCalls.length, 2);
	assert.equal(coldCalls[0].command, "dotnet");
	assert.equal(coldCalls[0].args[0], "build");
	assert.deepEqual(coldCalls[1], {
		command: winExe,
		args: ["--runtime-contract"],
	});
	assert.equal(
		coldCalls.some((c) => c.command === "dotnet" && c.args[0] === "run"),
		false,
		"never invokes dotnet run",
	);

	// clearPhotosDataLocation skips when MINNEX_HOME is set.
	assert.equal(
		clearPhotosDataLocation({
			env: { MINNEX_HOME: resolve(tmpdir(), "scratch-home") },
		}),
		false,
	);
});

test("desktop launch remote debugging origin override requires explicit opt-in", () => {
	assert.deepEqual(
		remoteDebuggingArgs({ MINNEX_DESKTOP_REMOTE_DEBUGGING_PORT: "9333" }),
		[
			"--remote-debugging-port=9333",
			"--remote-allow-origins=http://127.0.0.1:*,http://localhost:*",
		],
	);
	assert.deepEqual(
		remoteDebuggingArgs({ MINNEX_DESKTOP_REMOTE_DEBUGGING_PORT: "9" }),
		[
			"--remote-debugging-port=9",
			"--remote-allow-origins=http://127.0.0.1:*,http://localhost:*",
		],
	);
	assert.deepEqual(
		remoteDebuggingArgs({
			MINNEX_DESKTOP_REMOTE_DEBUGGING_PORT: "9333",
			MINNEX_DESKTOP_REMOTE_DEBUGGING_ALLOW_ORIGINS: "http://127.0.0.1:8977",
		}),
		[
			"--remote-debugging-port=9333",
			"--remote-allow-origins=http://127.0.0.1:8977",
		],
	);
});

test("started engine without a MINNEX_READY line sends zero probes and reports why it failed", async () => {
	const engine = fakeEngine({ up: true });
	const desktop = fakeElectron();
	const child = fakeEngineProcess();
	await launchElectronDesktop({
		electron: desktop.electron as never,
		env: { MINNEX_DESKTOP_START_SIDECAR: "1" },
		childProcess: {
			spawn() {
				queueMicrotask(() => {
					child.stdout.emit(
						"data",
						"Minnex Photos listens at http://127.0.0.1:54321. Open it once with http://127.0.0.1:54321/auth?code=abc\n",
					);
					child.stderr.emit("data", "Engine listening without ready line.\n");
				});
				return child as never;
			},
		},
		fetchImpl: engine.fetchImpl as never,
		startTimeoutMs: 80,
		retryDelayMs: 15,
	});

	assert.equal(
		engine.requests.length,
		0,
		"the desktop must never probe port 0 or any fallback URL before MINNEX_READY",
	);
	assert.deepEqual(desktop.shown.pages[0], { state: "starting", engine: "" });
	const failedPage = desktop.shown.pages.at(-1);
	assert.equal(failedPage?.state, "failed");
	assert.equal(
		failedPage?.reason,
		"The engine runs but did not say where it listens within 1 second.",
	);
	assert.equal(failedPage?.detail, "Engine listening without ready line.");
	assert.deepEqual(desktop.shown.appUrls, []);
});

test("started engine waits for a delayed MINNEX_READY line with a non-ASCII token path, sets the cookie, and opens the app", async () => {
	const { token, tokenFile, cleanup } = createTempTokenFile(
		"delayed-variable-token-1234567890",
		"minnex-tjøme-token-",
	);
	const announcedUrl = "http://127.0.0.1:51234";
	try {
		const engine = fakeEngine({ up: true });
		const desktop = fakeElectron();
		const stdoutStream = new PassThrough();
		const child = Object.assign(new EventEmitter(), {
			stdout: stdoutStream,
			stderr: Object.assign(new EventEmitter(), { setEncoding() {} }),
			kills: 0,
			kill() {
				child.kills += 1;
			},
		});
		let readyEmitted = false;
		const guardedFetch = async (input: URL | string, init: FetchInit = {}) => {
			assert.equal(
				readyEmitted,
				true,
				"no HTTP probe may run before MINNEX_READY arrives",
			);
			return engine.fetchImpl(input, init);
		};
		await launchElectronDesktop({
			electron: desktop.electron as never,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1" },
			childProcess: {
				spawn() {
					setTimeout(() => {
						stdoutStream.write(
							Buffer.from(
								`Minnex Photos listens at ${announcedUrl}. Open it once with ${announcedUrl}/auth?code=one-time\n`,
								"utf-8",
							),
						);
						const fullBytes = Buffer.from(
							`MINNEX_READY ${JSON.stringify({ app: "photos", url: announcedUrl, tokenFile })}\n`,
							"utf-8",
						);
						const splitIndex = fullBytes.indexOf(Buffer.from([0xc3, 0xb8])) + 1;
						assert.ok(
							splitIndex > 0,
							"encoded token path must contain the multi-byte UTF-8 sequence for ø",
						);
						stdoutStream.write(fullBytes.subarray(0, splitIndex));
						readyEmitted = true;
						stdoutStream.write(fullBytes.subarray(splitIndex));
					}, 60);
					return child as never;
				},
			},
			fetchImpl: guardedFetch as never,
			startTimeoutMs: 2_000,
			retryDelayMs: 20,
		});

		assert.deepEqual(desktop.shown.pages, [{ state: "starting", engine: "" }]);
		assert.deepEqual(desktop.shown.cookies, [
			{ name: "minnex_photos_token", value: token },
		]);
		assert.deepEqual(desktop.shown.appUrls, [`${announcedUrl}/`]);
		assert.deepEqual(
			engine.requests.map((request) => ({
				url: request.url,
				cookie: request.cookie,
			})),
			[
				{
					url: `${announcedUrl}/api/app/ready`,
					cookie: `minnex_photos_token=${token}`,
				},
				{ url: `${announcedUrl}/`, cookie: `minnex_photos_token=${token}` },
			],
		);
	} finally {
		cleanup();
	}
});

test("adopted engine flushing an unterminated MINNEX_READY line on exit opens the running app", async () => {
	const { token, tokenFile, cleanup } = createTempTokenFile(
		"adopted-unterminated-token-1234567890",
	);
	const adoptedUrl = "http://127.0.0.1:51239";
	try {
		const engine = fakeEngine({ up: true });
		const desktop = fakeElectron();
		const stdoutStream = new PassThrough();
		const child = Object.assign(new EventEmitter(), {
			stdout: stdoutStream,
			stderr: Object.assign(new EventEmitter(), { setEncoding() {} }),
			kills: 0,
			kill() {
				child.kills += 1;
			},
		});
		await launchElectronDesktop({
			electron: desktop.electron as never,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1" },
			childProcess: {
				spawn() {
					queueMicrotask(() => {
						stdoutStream.write(
							Buffer.from(
								`MINNEX_READY ${JSON.stringify({ app: "photos", url: adoptedUrl, tokenFile })}`,
								"utf-8",
							),
						);
						child.emit("exit", 0, null);
						stdoutStream.end();
					});
					return child as never;
				},
			},
			fetchImpl: engine.fetchImpl as never,
			startTimeoutMs: 2_000,
			retryDelayMs: 20,
		});

		assert.deepEqual(desktop.shown.cookies, [
			{ name: "minnex_photos_token", value: token },
		]);
		assert.deepEqual(desktop.shown.appUrls, [`${adoptedUrl}/`]);
	} finally {
		cleanup();
	}
});

test("parseReadyLine validates loopback URLs and token paths, and waitForEngine reports an unreadable token file", async () => {
	const absToken = resolve(tmpdir(), "minnex-ready-valid-token");
	assert.deepEqual(
		parseReadyLine(
			`MINNEX_READY ${JSON.stringify({ app: "photos", url: "http://127.0.0.1:44741", tokenFile: absToken })}`,
		),
		{ app: "photos", url: "http://127.0.0.1:44741", tokenFile: absToken },
	);
	for (const bad of [
		"MINNEX_READY not-json",
		"MINNEX_READY null",
		`MINNEX_READY ${JSON.stringify({ app: "node", url: "http://127.0.0.1:44741", tokenFile: absToken })}`,
		`MINNEX_READY ${JSON.stringify({ app: "photos", url: "http://127.0.0.1:0", tokenFile: absToken })}`,
		`MINNEX_READY ${JSON.stringify({ app: "photos", url: "http://127.0.0.1:70000", tokenFile: absToken })}`,
		`MINNEX_READY ${JSON.stringify({ app: "photos", url: "http://example.com:44741", tokenFile: absToken })}`,
		`MINNEX_READY ${JSON.stringify({ app: "photos", url: "http://127.0.0.1:44741", tokenFile: "" })}`,
		`MINNEX_READY ${JSON.stringify({ app: "photos", url: "http://127.0.0.1:44741", tokenFile: "relative/token" })}`,
		`MINNEX_READY ${JSON.stringify({ app: "photos", url: "http://127.0.0.1:44741", tokenFile: `${absToken}/../escape` })}`,
		`MINNEX_READY ${JSON.stringify({ app: "photos", url: "http://127.0.0.1:44741", tokenFile: `${absToken}\0bad` })}`,
		"OTHER_PREFIX {}",
	]) {
		assert.equal(parseReadyLine(bad), null, `must reject: ${bad}`);
	}

	const missingTokenPath = join(
		tmpdir(),
		`minnex-missing-token-${Date.now()}-${Math.random().toString(16).slice(2)}`,
	);
	const engine = fakeEngine({ up: true });
	const outcome = await waitForEngine({
		env: {},
		fetchImpl: engine.fetchImpl as never,
		engine: runningEngine({
			app: "photos",
			url: engineUrl,
			tokenFile: missingTokenPath,
		}) as never,
		retryDelayMs: 20,
	});
	assert.equal(outcome.ready, false);
	assert.equal(outcome.reason, "The engine token file could not be read.");
	assert.equal(engine.requests.length, 0);
});

test("real sidecar with MINNEX_PHOTOS_HOME and no MINNEX_APPS_DIR opens the desktop window without manual sign-in or an app record", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-desktop-e2e-var-"));
	const photosHome = join(scratch, "scratch-photos");
	const localRoot = join(scratch, "local-root");
	const localAppData = join(scratch, "local");
	const xdgState = join(scratch, "state");
	const xdgCache = join(scratch, "cache");
	const xdgData = join(scratch, "data");
	const homeDir = join(scratch, "home");
	mkdirSync(photosHome, { recursive: true });
	mkdirSync(homeDir, { recursive: true });

	const sidecarDll = resolve(
		repositoryRoot,
		"sidecar",
		"Minnex.Photos.Sidecar",
		"bin",
		"Debug",
		"net10.0",
		"minnex-photos.dll",
	);
	assert.equal(
		existsSync(sidecarDll),
		true,
		"built sidecar binary must exist before running desktop E2E",
	);
	const env: Record<string, string | undefined> = Object.fromEntries(
		Object.entries({
			...process.env,
			MINNEX_DESKTOP_START_SIDECAR: "1",
			MINNEX_PROCESSING_PROFILE: "offline-validation",
			MINNEX_DISABLE_NETWORK: "1",
			MINNEX_APP_ROOT: resolve(repositoryRoot, "apps", "web", "src"),
			MINNEX_PHOTOS_HOME: photosHome,
			MINNEX_LOCAL_ROOT: localRoot,
			MINNEX_ARCHIVE_HOME: join(scratch, "archive-home"),
			MINNEX_PACKS_DIR: join(scratch, "packs"),
			LOCALAPPDATA: localAppData,
			XDG_STATE_HOME: xdgState,
			XDG_CACHE_HOME: xdgCache,
			XDG_DATA_HOME: xdgData,
			HOME: homeDir,
		}).filter(
			([key]) =>
				key !== "MINNEX_SIDECAR_URL" &&
				key !== "MINNEX_HOME" &&
				key !== "MINNEX_APPS_DIR" &&
				key !== "MINNEX_LIBRARY_SOURCE_ROOT",
		),
	);

	const defaultAppsRecord =
		process.platform === "win32"
			? join(localAppData, "Minnex", "Apps", "photos.json")
			: process.platform === "darwin"
				? join(
						homeDir,
						"Library",
						"Application Support",
						"Minnex",
						"Apps",
						"photos.json",
					)
				: join(xdgData, "minnex", "apps", "photos.json");

	const spawnedChildren: ReturnType<typeof spawn>[] = [];
	const spawnSidecar = {
		spawn(
			_command: string,
			_args: readonly string[],
			options: Parameters<typeof spawn>[2],
		) {
			const child = spawn("dotnet", [sidecarDll], options);
			spawnedChildren.push(child);
			return child;
		},
	} as never;

	const desktop = fakeElectron();
	try {
		await launchElectronDesktop({
			electron: desktop.electron as never,
			env,
			childProcess: spawnSidecar,
		});

		assert.deepEqual(desktop.shown.pages, [{ state: "starting", engine: "" }]);
		assert.equal(
			desktop.shown.appUrls.length,
			1,
			"desktop opens the app without manual sign-in",
		);
		const openedAppUrl = desktop.shown.appUrls[0];
		assert.match(openedAppUrl, /^http:\/\/127\.0\.0\.1:[1-9]\d*\/$/);
		const tokenCookie = desktop.shown.cookies.find(
			(cookie) => cookie.name === "minnex_photos_token",
		);
		assert.ok(
			tokenCookie && tokenCookie.value.length === 43,
			"desktop sets the launch token cookie",
		);
		assert.equal(
			existsSync(defaultAppsRecord),
			false,
			"MINNEX_PHOTOS_HOME start writes no app record",
		);

		const unauthenticated = await fetch(
			new URL("/api/app/ready", openedAppUrl),
		);
		assert.equal(
			unauthenticated.status,
			401,
			"unauthenticated /api/app/ready is rejected",
		);
		const authenticated = await fetch(new URL("/api/app/ready", openedAppUrl), {
			headers: { cookie: `minnex_photos_token=${tokenCookie.value}` },
		});
		assert.equal(
			authenticated.status,
			200,
			"desktop cookie authenticates /api/app/ready",
		);
	} finally {
		desktop.appHandlers.get("before-quit")?.({ preventDefault() {} });
		await eventually(
			() =>
				spawnedChildren.every(
					(child) => child.exitCode !== null || child.signalCode !== null,
				),
			"spawned sidecar process exits",
			15_000,
		).catch(() => {});
		for (const child of spawnedChildren) {
			if (child.exitCode === null && child.signalCode === null) {
				child.kill();
			}
		}
		assert.equal(
			existsSync(defaultAppsRecord),
			false,
			"shutdown still writes no app record",
		);
		rmSync(scratch, {
			recursive: true,
			force: true,
			maxRetries: 10,
			retryDelay: 100,
		});
	}
});

test("packaged desktop spawns bundled sidecar directly without node or MINNEX_DESKTOP_START_SIDECAR", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-desktop-packaged-"));
	const { tokenFile, cleanup } = createTempTokenFile();
	try {
		const resourcesDir = join(scratch, "resources");
		const sidecarDir = join(resourcesDir, "sidecar");
		mkdirSync(sidecarDir, { recursive: true });
		const binaryName =
			process.platform === "win32" ? "minnex-photos.exe" : "minnex-photos";
		const sidecarBin = join(sidecarDir, binaryName);
		writeFileSync(sidecarBin, "native-sidecar", "utf8");

		assert.equal(resolvePackagedSidecarBinary({ resourcesDir }), sidecarBin);
		assert.equal(
			shouldStartLocalEngine({ env: {}, isPackaged: true, resourcesDir }),
			true,
		);
		assert.equal(
			shouldStartLocalEngine({
				env: { MINNEX_DESKTOP_START_SIDECAR: "0" },
				isPackaged: true,
				resourcesDir,
			}),
			false,
		);
		assert.equal(
			shouldStartLocalEngine({
				env: { MINNEX_SIDECAR_URL: engineUrl },
				isPackaged: true,
				resourcesDir,
			}),
			false,
		);
		assert.deepEqual(
			resolveEngineLaunchSpec({ env: {}, isPackaged: true, resourcesDir }),
			{
				kind: "packaged",
				command: sidecarBin,
				args: [],
				cwd: sidecarDir,
			},
		);

		const spawned: {
			command: string;
			args: readonly string[];
			options: Record<string, unknown>;
		}[] = [];
		const engine = fakeEngine({ up: true });
		const desktop = fakeElectron();
		(desktop.electron.app as Record<string, unknown>).isPackaged = true;

		await launchElectronDesktop({
			electron: desktop.electron as never,
			env: {},
			resourcesDir,
			childProcess: {
				spawn(command: string, args: readonly string[], options: unknown) {
					spawned.push({
						command,
						args,
						options: options as Record<string, unknown>,
					});
					const child = fakeEngineProcess();
					emitReadyLine(child, engineUrl, tokenFile);
					return child as never;
				},
			},
			fetchImpl: engine.fetchImpl as never,
		});

		assert.equal(spawned.length, 1);
		assert.equal(spawned[0].command, sidecarBin);
		assert.deepEqual(spawned[0].args, []);
		assert.equal(resolve(String(spawned[0].options.cwd)), resolve(sidecarDir));
		assert.deepEqual(desktop.shown.appUrls, [appUrl]);
	} finally {
		cleanup();
		rmSync(scratch, { recursive: true, force: true });
	}
});

test("packaged --minnex-services=install and --minnex-services=uninstall run headlessly and preserve MINNEX_HOME and Packs", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-desktop-svc-cli-"));
	try {
		const resourcesDir = join(scratch, "resources");
		const servicesDir = join(scratch, "local", "Services");
		const minnexHome = join(scratch, "Minnex");
		const packsDir = join(scratch, "Packs");
		mkdirSync(join(minnexHome, "Photos"), { recursive: true });
		mkdirSync(packsDir, { recursive: true });
		writeFileSync(join(minnexHome, "Photos", "keep.txt"), "user-data", "utf8");
		writeFileSync(join(packsDir, "model.pack"), "pack-data", "utf8");

		for (const svc of ["node", "user"]) {
			const dir = join(resourcesDir, "services", svc);
			mkdirSync(dir, { recursive: true });
			writeFileSync(join(dir, `minnex-${svc}`), "bin", "utf8");
			writeFileSync(
				join(dir, "service.json"),
				JSON.stringify({
					format: SERVICE_MANIFEST_FORMAT,
					app: svc,
					version: "0.1.0",
					command: `minnex-${svc}`,
					args: [],
				}),
				"utf8",
			);
		}
		writeFileSync(
			join(resourcesDir, "services", "services.json"),
			JSON.stringify({
				format: SERVICES_BUNDLE_FORMAT,
				target: "win-x64",
				services: {
					node: {
						version: "0.1.0",
						archive: "minnex-node-0.1.0-win-x64.tar.gz",
						sha256: "a".repeat(64),
					},
					user: {
						version: "0.1.0",
						archive: "minnex-user-0.1.0-win-x64.tar.gz",
						sha256: "b".repeat(64),
					},
				},
			}),
			"utf8",
		);

		let whenReadyCalled = false;
		const exitCodes: number[] = [];
		const headlessElectron = {
			app: {
				async whenReady() {
					whenReadyCalled = true;
				},
				on() {},
				quit() {},
			},
			BrowserWindow: class {
				constructor() {
					throw new Error(
						"BrowserWindow must not be opened during --minnex-services CLI hooks",
					);
				}
			},
		};

		const installRes = await launchElectronDesktop({
			electron: headlessElectron as never,
			argv: ["MinnexPhotos.exe", "--minnex-services=install"],
			env: {
				MINNEX_HOME: minnexHome,
				MINNEX_PACKS_DIR: packsDir,
				MINNEX_SERVICES_DIR: servicesDir,
				MINNEX_APPS_DIR: join(scratch, "Apps"),
				MINNEX_LOCAL_ROOT: join(scratch, "Local"),
			},
			resourcesDir,
			exitProcess: (code: number) => exitCodes.push(code),
		});
		assert.equal(whenReadyCalled, false);
		assert.equal(installRes.exitCode, 0);
		assert.deepEqual(exitCodes, [0]);
		assert.equal(
			existsSync(join(servicesDir, "node", "service.json")),
			true,
		);
		assert.equal(
			existsSync(join(servicesDir, "user", "service.json")),
			true,
		);
		assert.equal(existsSync(join(servicesDir, "clients", "photos.json")), true);

		// Add another live client: uninstalling photos must keep node/user intact.
		const otherAppBin = join(scratch, "MinnexStudio.exe");
		writeFileSync(otherAppBin, "studio", "utf8");
		writeFileSync(
			join(servicesDir, "clients", "studio.json"),
			JSON.stringify({
				format: "minnex.services-client/1",
				app: "studio",
				productName: "Minnex Studio",
				version: "1.0.0",
				program: otherAppBin,
				services: { node: "0.1.0" },
				updatedAt: new Date().toISOString(),
			}),
			"utf8",
		);

		const keepRes = await launchElectronDesktop({
			electron: headlessElectron as never,
			argv: ["MinnexPhotos.exe", "--minnex-services=uninstall"],
			env: {
				MINNEX_HOME: minnexHome,
				MINNEX_PACKS_DIR: packsDir,
				MINNEX_SERVICES_DIR: servicesDir,
				MINNEX_APPS_DIR: join(scratch, "Apps"),
				MINNEX_LOCAL_ROOT: join(scratch, "Local"),
			},
			exitProcess: (code: number) => exitCodes.push(code),
		});
		assert.equal(keepRes.exitCode, 0);
		assert.equal(
			existsSync(join(servicesDir, "clients", "photos.json")),
			false,
		);
		assert.equal(
			existsSync(join(servicesDir, "node", "service.json")),
			true,
			"other client keeps services",
		);

		// Remove the other client program so photos uninstall removes carried services cleanly without touching MINNEX_HOME or Packs.
		rmSync(otherAppBin, { force: true });
		const finalUninstall = await uninstallCarriedServices({
			servicesDir,
			env: {
				MINNEX_HOME: minnexHome,
				MINNEX_PACKS_DIR: packsDir,
				MINNEX_APPS_DIR: join(scratch, "Apps"),
			},
		});
		assert.deepEqual(finalUninstall.removed, ["node", "user"]);
		assert.equal(finalUninstall.removedServicesDir, true);
		assert.equal(existsSync(servicesDir), false);
		assert.equal(
			readFileSync(join(minnexHome, "Photos", "keep.txt"), "utf8"),
			"user-data",
		);
		assert.equal(
			readFileSync(join(packsDir, "model.pack"), "utf8"),
			"pack-data",
		);

		// Negative case: unmarked folder is never modified on uninstall.
		const unmarked = join(scratch, "unmarked");
		mkdirSync(unmarked, { recursive: true });
		writeFileSync(join(unmarked, "user.txt"), "keep", "utf8");
		const skipped = await uninstallCarriedServices({
			servicesDir: unmarked,
			env: {},
		});
		assert.equal(skipped.skipped, true);
		assert.equal(existsSync(join(unmarked, "user.txt")), true);
		assert.equal(existsSync(join(unmarked, SERVICES_MARKER)), false);
	} finally {
		rmSync(scratch, { recursive: true, force: true });
	}
});

test("MINNEX_DESKTOP_SMOKE records events.jsonl, window.txt, window.png, result.json and quits cleanly on pass and fail", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-desktop-smoke-"));
	const { tokenFile, cleanup } = createTempTokenFile();
	try {
		const fakePng = Buffer.from([
			0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x00,
		]);
		const makeSmokeElectron = ({
			pageText,
			httpStatus = 200,
		}: { pageText: string; httpStatus?: number }) => {
			let quits = 0;
			const handlers = new Map<string, (...args: unknown[]) => void>();
			const electron = {
				app: {
					isPackaged: true,
					getVersion: () => "0.8.0",
					setPath() {},
					async whenReady() {},
					on() {},
					quit() {
						quits += 1;
					},
				},
				BrowserWindow: class {
					readonly webContents = {
						session: { cookies: { async set() {} } },
						on(name: string, fn: (...args: unknown[]) => void) {
							handlers.set(name, fn);
						},
						setWindowOpenHandler() {},
						getURL: () => appUrl,
						async executeJavaScript() {
							return pageText;
						},
						async capturePage() {
							return { toPNG: () => fakePng };
						},
					};
					isDestroyed() {
						return false;
					}
					getTitle() {
						return "Minnex Photos";
					}
					on() {}
					async loadFile() {}
					async loadURL(url: string) {
						handlers.get("did-navigate")?.({}, url, httpStatus);
					}
					show() {}
					focus() {}
				},
			};
			return {
				electron,
				get quits() {
					return quits;
				},
			};
		};

		// Passing smoke test
		const passDir = join(scratch, "pass");
		const passElectron = makeSmokeElectron({
			pageText: "Welcome to Minnex Photos library",
		});
		const passChild = fakeEngineProcess();
		const passEngine = fakeEngine({
			up: true,
			onShutdown: () => setTimeout(() => passChild.emit("exit", 0, null), 5),
		});
		await launchElectronDesktop({
			electron: passElectron.electron as never,
			env: {
				MINNEX_DESKTOP_START_SIDECAR: "1",
				MINNEX_DESKTOP_SMOKE: passDir,
				MINNEX_DESKTOP_SMOKE_EXPECT: "Minnex Photos",
			},
			childProcess: {
				spawn() {
					emitReadyLine(passChild, engineUrl, tokenFile);
					return passChild as never;
				},
			},
			fetchImpl: passEngine.fetchImpl as never,
			smokeWaitMs: 500,
		});
		assert.equal(passElectron.quits, 1);
		assert.equal(
			passChild.kills,
			1,
			"sidecar stopped cleanly before app.quit()",
		);
		const passResult = JSON.parse(
			readFileSync(join(passDir, "result.json"), "utf8"),
		);
		assert.equal(passResult.ok, true);
		assert.equal(passResult.app, "photos");
		assert.equal(passResult.productName, "Minnex Photos");
		assert.equal(passResult.version, "0.8.0");
		assert.equal(passResult.status, 200);
		assert.equal(passResult.title, "Minnex Photos");
		assert.ok(passResult.textLength > 0);
		assert.equal(
			readFileSync(join(passDir, "window.txt"), "utf8"),
			"Welcome to Minnex Photos library",
		);
		assert.deepEqual(readFileSync(join(passDir, "window.png")), fakePng);
		assert.ok(
			readFileSync(join(passDir, "events.jsonl"), "utf8").includes(
				'"type":"smoke-finish"',
			),
		);

		// Failing smoke test: expected text missing
		const missDir = join(scratch, "missing-expect");
		const missElectron = makeSmokeElectron({ pageText: "Empty screen" });
		const missChild = fakeEngineProcess();
		await launchElectronDesktop({
			electron: missElectron.electron as never,
			env: {
				MINNEX_DESKTOP_START_SIDECAR: "1",
				MINNEX_DESKTOP_SMOKE: missDir,
				MINNEX_DESKTOP_SMOKE_EXPECT: "Minnex Photos",
			},
			childProcess: {
				spawn() {
					emitReadyLine(missChild, engineUrl, tokenFile);
					return missChild as never;
				},
			},
			fetchImpl: fakeEngine({
				up: true,
				onShutdown: () => setTimeout(() => missChild.emit("exit", 0, null), 5),
			}).fetchImpl as never,
			smokeWaitMs: 120,
		});
		assert.equal(missElectron.quits, 1);
		const missResult = JSON.parse(
			readFileSync(join(missDir, "result.json"), "utf8"),
		);
		assert.equal(missResult.ok, false);
		assert.match(missResult.reason, /does not show "Minnex Photos"/);

		// Failing smoke test: HTTP 500 response
		const errHttpDir = join(scratch, "http-500");
		const errHttpElectron = makeSmokeElectron({
			pageText: "Internal Server Error",
			httpStatus: 500,
		});
		const errHttpChild = fakeEngineProcess();
		await launchElectronDesktop({
			electron: errHttpElectron.electron as never,
			env: {
				MINNEX_DESKTOP_START_SIDECAR: "1",
				MINNEX_DESKTOP_SMOKE: errHttpDir,
			},
			childProcess: {
				spawn() {
					emitReadyLine(errHttpChild, engineUrl, tokenFile);
					return errHttpChild as never;
				},
			},
			fetchImpl: fakeEngine({
				up: true,
				onShutdown: () =>
					setTimeout(() => errHttpChild.emit("exit", 0, null), 5),
			}).fetchImpl as never,
			smokeWaitMs: 120,
		});
		assert.equal(errHttpElectron.quits, 1);
		const errHttpResult = JSON.parse(
			readFileSync(join(errHttpDir, "result.json"), "utf8"),
		);
		assert.equal(errHttpResult.ok, false);
		assert.equal(errHttpResult.status, 500);
		assert.match(errHttpResult.reason, /HTTP 500/);

		// Failing smoke test: engine crashes before ready
		const crashDir = join(scratch, "crash");
		const crashElectron = makeSmokeElectron({
			pageText: "Minnex.Photos could not start",
		});
		await launchElectronDesktop({
			electron: crashElectron.electron as never,
			env: {
				MINNEX_DESKTOP_START_SIDECAR: "1",
				MINNEX_DESKTOP_SMOKE: crashDir,
			},
			childProcess: {
				spawn() {
					const c = fakeEngineProcess();
					queueMicrotask(() => {
						c.stderr.emit("data", "fatal boot error\n");
						c.emit("exit", 2, null);
					});
					return c as never;
				},
			},
			fetchImpl: fakeEngine({ up: false }).fetchImpl as never,
			smokeWaitMs: 120,
		});
		assert.equal(crashElectron.quits, 1);
		const crashResult = JSON.parse(
			readFileSync(join(crashDir, "result.json"), "utf8"),
		);
		assert.equal(crashResult.ok, false);
		assert.match(crashResult.reason, /stopped before it was ready/);
	} finally {
		cleanup();
		rmSync(scratch, { recursive: true, force: true });
	}
});

test("desktop startup sets app name to Minnex Photos and disables OS keychain switches before whenReady only when no sealed remote credential exists", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-keychain-test-"));
	const localRoot = join(scratch, "local-root");
	const remoteConnectionFile = join(scratch, "remote-connection.json");
	writeFileSync(
		remoteConnectionFile,
		JSON.stringify({
			format: "minnex.remote-connection/1",
			mode: "local",
			remote: {
				url: "https://remote.example.test:8443/photos/",
				encryptedToken: {
					scheme: "safeStorage",
					ciphertextBase64: Buffer.from("sealed-token").toString("base64"),
				},
			},
		}),
		"utf8",
	);
	try {
		const runCase = async (
			platform: "darwin" | "linux" | "win32",
			connectionFile: string | null = null,
		) => {
			const events: string[] = [];
			const switches: [string, string | undefined][] = [];
			const desktop = fakeElectron({
				whenReady: async () => {
					events.push("whenReady");
				},
			});
			const app = desktop.electron.app as Record<string, unknown>;
			app.setName = (name: string) => {
				events.push(`setName:${name}`);
			};
			const userDataPaths: string[] = [];
			app.setPath = (name: string, value?: string) => {
				events.push(`setPath:${name}`);
				if (name === "userData" && typeof value === "string") {
					userDataPaths.push(value);
				}
			};
			app.commandLine = {
				appendSwitch(name: string, value?: string) {
					switches.push([name, value]);
					events.push(
						value === undefined ? `switch:${name}` : `switch:${name}=${value}`,
					);
				},
			};
			const engine = fakeEngine({ up: true });
			await launchElectronDesktop({
				electron: desktop.electron as never,
				platform,
				remoteConnectionFile: connectionFile,
				env: {
					MINNEX_DESKTOP_START_SIDECAR: "0",
					MINNEX_SIDECAR_URL: engineUrl,
					MINNEX_LOCAL_ROOT: localRoot,
				},
				fetchImpl: engine.fetchImpl as never,
			});
			return { events, switches, userDataPaths };
		};

		const mac = await runCase("darwin");
		// Electron userData lives inside the Minnex local folder, never in a separate top-level profile folder.
		assert.deepEqual(mac.userDataPaths, [join(localRoot, "Photos", "Desktop")]);
		assert.ok(
			mac.events.indexOf("setPath:userData") < mac.events.indexOf("whenReady"),
		);
		assert.deepEqual(mac.switches, [["use-mock-keychain", undefined]]);
		assert.equal(mac.events[0], "setName:Minnex Photos");
		assert.ok(
			mac.events.indexOf("setName:Minnex Photos") <
				mac.events.indexOf("setPath:userData"),
		);
		assert.ok(
			mac.events.indexOf("switch:use-mock-keychain") <
				mac.events.indexOf("whenReady"),
		);

		const linux = await runCase("linux");
		assert.deepEqual(linux.userDataPaths, [join(localRoot, "Photos", "Desktop")]);
		assert.deepEqual(linux.switches, [
			["password-store", "basic"],
			["ozone-platform-hint", "auto"],
		]);
		assert.equal(linux.events[0], "setName:Minnex Photos");
		assert.ok(
			linux.events.indexOf("switch:password-store=basic") <
				linux.events.indexOf("whenReady"),
		);

		const win = await runCase("win32");
		assert.deepEqual(win.userDataPaths, [join(localRoot, "Photos", "Desktop")]);
		assert.deepEqual(win.switches, []);
		assert.equal(win.events[0], "setName:Minnex Photos");
		assert.ok(
			win.events.indexOf("setName:Minnex Photos") <
				win.events.indexOf("whenReady"),
		);

		// When a safeStorage-sealed remote credential exists, keep the OS keychain enabled.
		const macRemote = await runCase("darwin", remoteConnectionFile);
		assert.deepEqual(macRemote.switches, []);
		assert.equal(macRemote.events[0], "setName:Minnex Photos");

		const linuxRemote = await runCase("linux", remoteConnectionFile);
		assert.deepEqual(linuxRemote.switches, [["ozone-platform-hint", "auto"]]);
		assert.equal(linuxRemote.events[0], "setName:Minnex Photos");
	} finally {
		rmSync(scratch, { recursive: true, force: true });
	}
});

test("window shows immediately, parses MINNEX_STARTUP_STEP live into start.html, and kills hung sidecar process tree on quit timeout", async () => {
	assert.equal(createElectronWindowOptions().show, true, "desktop window must show immediately on launch");

	assert.deepEqual(
		parseStartupStepLine('MINNEX_STARTUP_STEP {"phase":"database","label":"Opening library database..."}'),
		{ phase: "database", label: "Opening library database..." },
	);
	assert.equal(parseStartupStepLine("MINNEX_STARTUP_STEP {bad json"), null);
	assert.equal(parseStartupStepLine('MINNEX_STARTUP_STEP {"phase":"","label":"Missing phase"}'), null);

	const { tokenFile, cleanup } = createTempTokenFile();
	try {
		const killOrder: string[] = [];
		const child = Object.assign(fakeEngineProcess(), {
			pid: 42424,
			kill(sig?: string) {
				killOrder.push(`child.kill:${sig ?? "default"}`);
			},
		});
		const executedScripts: string[] = [];
		const spawnSyncCalls: { command: string; args: string[] }[] = [];
		// Engine never exits on /api/app/runtime/shutdown so we verify bounded timeout + deterministic process tree kill.
		const engine = fakeEngine({ up: true });
		const desktop = fakeElectron();
		const origBrowserWindow = desktop.electron.BrowserWindow;
		desktop.electron.BrowserWindow = class extends origBrowserWindow {
			constructor(options: unknown) {
				super(options);
				(this.webContents as Record<string, unknown>).executeJavaScript = async (code: string) => {
					executedScripts.push(code);
				};
			}
		};

		const launchPromise = launchElectronDesktop({
			electron: desktop.electron as never,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1" },
			platform: "win32",
			shutdownTimeoutMs: 40,
			spawnSyncImpl: (command: string, args: string[]) => {
				killOrder.push(`${command}:${args.join(" ")}`);
				spawnSyncCalls.push({ command, args });
				return { status: 0 };
			},
			childProcess: {
				spawn() {
					setTimeout(() => {
						child.stdout.emit("data", 'MINNEX_STARTUP_STEP {"phase":"library-folder","label":"Checking library folder..."}\n');
						child.stdout.emit("data", 'MINNEX_STARTUP_STEP {"phase":"database","label":"Opening library database..."}\n');
						child.stdout.emit("data", `MINNEX_READY ${JSON.stringify({ app: "photos", url: engineUrl, tokenFile })}\n`);
					}, 10);
					return child as never;
				},
			},
			fetchImpl: engine.fetchImpl as never,
			retryDelayMs: 5,
		});

		await launchPromise;
		assert.ok(
			executedScripts.some((script) => script.includes("Checking library folder...")),
			"live MINNEX_STARTUP_STEP lines update start.html status text",
		);
		assert.ok(
			executedScripts.some((script) => script.includes("Opening library database...")),
			"subsequent startup phases update start.html live",
		);

		// Trigger quit: sidecar ignores shutdown and stays alive -> bounded timeout expires -> taskkill /PID /T /F runs.
		desktop.appHandlers.get("before-quit")?.({ preventDefault() {} });
		await eventually(() => desktop.quits === 1, "desktop quits after bounded shutdown timeout");
		assert.ok(
			engine.requests.some((req) => req.method === "POST" && req.path === "/api/app/runtime/shutdown"),
			"quitting calls /api/app/runtime/shutdown first",
		);
		assert.deepEqual(
			spawnSyncCalls,
			[{ command: "taskkill", args: ["/PID", "42424", "/T", "/F"] }],
			"hung sidecar process tree is deterministically killed on Windows after shutdown timeout",
		);
		assert.deepEqual(
			killOrder,
			["taskkill:/PID 42424 /T /F"],
			"Windows force-stop runs taskkill /T before any parent-only child.kill() so grandchildren are never reparented",
		);

		// Verify POSIX process-group SIGKILL (-pid) + direct child SIGKILL in terminateChildProcessTree.
		const posixSignals: string[] = [];
		const groupKills: Array<{ pid: number; signal?: string | number }> = [];
		terminateChildProcessTree(
			{ pid: 99999, kill(sig?: string) { posixSignals.push(sig ?? "SIGTERM"); } },
			{
				platform: "darwin",
				killImpl: (targetPid, signal) => {
					groupKills.push({ pid: targetPid, signal });
				},
			},
		);
		assert.deepEqual(groupKills, [{ pid: -99999, signal: "SIGKILL" }], "POSIX force-kill signals the negative process-group PID first");
		assert.deepEqual(posixSignals, ["SIGKILL"]);

		// Verify Windows taskkill nonzero exit falls back to child.kill('SIGKILL').
		const winFallbackSignals: string[] = [];
		terminateChildProcessTree(
			{ pid: 88888, kill(sig?: string) { winFallbackSignals.push(sig ?? "SIGTERM"); } },
			{
				platform: "win32",
				spawnSyncImpl: () => ({ status: 128 }),
			},
		);
		assert.deepEqual(winFallbackSignals, ["SIGKILL"], "Windows failed taskkill falls back to direct SIGKILL");
	} finally {
		cleanup();
	}
});

test("packaged desktop startup shows the window with shared-services progress before upgrading carried services and launching the sidecar", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-desktop-svc-start-"));
	const { tokenFile, cleanup } = createTempTokenFile();
	try {
		const resourcesDir = join(scratch, "resources");
		const servicesDir = join(scratch, "Services");
		const appsDir = join(scratch, "Apps");
		const nodeDir = join(resourcesDir, "services", "node");
		mkdirSync(nodeDir, { recursive: true });
		mkdirSync(appsDir, { recursive: true });
		writeFileSync(join(nodeDir, "minnex-node"), "binary-0.8.13", "utf8");
		writeFileSync(
			join(nodeDir, "service.json"),
			JSON.stringify({
				format: SERVICE_MANIFEST_FORMAT,
				app: "node",
				version: "0.8.13",
				command: "minnex-node",
				args: [],
			}),
			"utf8",
		);
		writeFileSync(
			join(resourcesDir, "services", "services.json"),
			JSON.stringify({
				format: SERVICES_BUNDLE_FORMAT,
				target: "osx-arm64",
				services: {
					node: {
						version: "0.8.13",
						archive: "minnex-node-0.8.13-osx-arm64.tar.gz",
						sha256: "a".repeat(64),
					},
				},
			}),
			"utf8",
		);

		const events: string[] = [];
		const executedScripts: string[] = [];
		const loadedQueries: Array<Record<string, string>> = [];
		const engineUrl = "http://127.0.0.1:44741";
		const engine = fakeEngine({ up: true });
		const child = fakeEngineProcess();
		const desktop = fakeElectron();
		const origBrowserWindow = desktop.electron.BrowserWindow;
		desktop.electron.BrowserWindow = class extends origBrowserWindow {
			constructor(options: unknown) {
				super(options);
				const origShow = this.show?.bind(this);
				this.show = () => {
					events.push("window-shown");
					origShow?.();
				};
				const origLoadFile = this.loadFile.bind(this);
				this.loadFile = async (filePath, loadOpts) => {
					if (loadOpts?.query) {
						loadedQueries.push(loadOpts.query);
						events.push(`start-page:${loadOpts.query.stepPhase ?? ""}`);
					}
					return origLoadFile(filePath, loadOpts);
				};
				(this.webContents as Record<string, unknown>).executeJavaScript = async (
					code: string,
				) => {
					executedScripts.push(code);
				};
			}
		};

		await launchElectronDesktop({
			electron: desktop.electron as never,
			env: {
				MINNEX_DESKTOP_START_SIDECAR: "1",
				MINNEX_HOME: join(scratch, "Minnex"),
				MINNEX_PACKS_DIR: join(scratch, "Packs"),
				MINNEX_APPS_DIR: appsDir,
				MINNEX_LOCAL_ROOT: join(scratch, "Local"),
			},
			resourcesDir,
			servicesDir,
			childProcess: {
				spawn() {
					events.push(
						existsSync(join(servicesDir, "node", "service.json"))
							? "engine-spawned-after-services"
							: "engine-spawned-before-services",
					);
					setTimeout(() => {
						child.stdout.emit(
							"data",
							`MINNEX_READY ${JSON.stringify({ app: "photos", url: engineUrl, tokenFile })}\n`,
						);
					}, 10);
					return child as never;
				},
			},
			fetchImpl: engine.fetchImpl as never,
			retryDelayMs: 5,
		});

		assert.equal(events[0], "window-shown", "window must appear before carried service install");
		assert.equal(events[1], "start-page:services", "start page must show shared-services phase immediately");
		assert.equal(
			events.includes("engine-spawned-after-services"),
			true,
			"engine must spawn only after carried services finish installing",
		);
		assert.equal(loadedQueries[0]?.stepLabel, "Updating shared services…");
		assert.ok(
			executedScripts.some((script) => script.includes("Updating Minnex Node")),
			"live service-upgrade progress updates start.html",
		);
	} finally {
		cleanup();
		rmSync(scratch, { recursive: true, force: true });
	}
});

test("macOS Dock reopen while carried-service drain is in flight never starts the sidecar early, and carried-service failures surface on start.html with retry", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-desktop-svc-race-"));
	const { tokenFile, cleanup } = createTempTokenFile();
	let releaseDrain: () => void = () => {};
	try {
		const resourcesDir = join(scratch, "resources");
		const servicesDir = join(scratch, "Services");
		const nodeDir = join(resourcesDir, "services", "node");
		mkdirSync(nodeDir, { recursive: true });
		writeFileSync(join(nodeDir, "minnex-node"), "binary-0.8.13", "utf8");
		writeFileSync(
			join(nodeDir, "service.json"),
			JSON.stringify({
				format: SERVICE_MANIFEST_FORMAT,
				app: "node",
				version: "0.8.13",
				command: "minnex-node",
				args: [],
			}),
			"utf8",
		);
		writeFileSync(
			join(resourcesDir, "services", "services.json"),
			JSON.stringify({
				format: SERVICES_BUNDLE_FORMAT,
				target: "osx-arm64",
				services: {
					node: {
						version: "0.8.13",
						archive: "minnex-node-0.8.13-osx-arm64.tar.gz",
						sha256: "a".repeat(64),
					},
				},
			}),
			"utf8",
		);

		const env = {
			MINNEX_DESKTOP_START_SIDECAR: "1",
			MINNEX_HOME: join(scratch, "Minnex"),
			MINNEX_PACKS_DIR: join(scratch, "Packs"),
			MINNEX_APPS_DIR: join(scratch, "Apps"),
			MINNEX_LOCAL_ROOT: join(scratch, "Local"),
		};

		// Case 1: User closes the window during an in-flight drain and clicks the Dock icon (activate).
		// focusOrReopenWindow must NOT spawn the sidecar until carried-service drain resolves!
		let drainStarted = false;
		let drainDone = false;
		let spawnCalls = 0;
		let spawnedBeforeDrainDone = false;
		const engine = fakeEngine({ up: true });
		const desktop = fakeElectron();
		const createdWindows: Array<{ closeWindow(): void }> = [];
		const OrigBrowserWindow = desktop.electron.BrowserWindow;
		desktop.electron.BrowserWindow = class extends OrigBrowserWindow {
			readonly #closedHandlers: Array<() => void> = [];
			constructor(options: unknown) {
				super(options);
				createdWindows.push(this);
			}
			override on(eventName?: string, handler?: () => void) {
				if (eventName === "closed" && typeof handler === "function") {
					this.#closedHandlers.push(handler);
				}
			}
			closeWindow() {
				for (const fn of this.#closedHandlers) {
					fn();
				}
			}
		};

		const launchPromise = launchElectronDesktop({
			electron: desktop.electron as never,
			platform: "darwin",
			env,
			resourcesDir,
			servicesDir,
			installCarriedServicesImpl: async ({ onProgress }) => {
				drainStarted = true;
				onProgress?.("Waiting for Minnex Node to finish…");
				await new Promise<void>((resolvePromise) => {
					releaseDrain = resolvePromise;
				});
				drainDone = true;
				return { installed: [], skipped: false, servicesDir };
			},
			childProcess: {
				spawn() {
					spawnCalls += 1;
					if (!drainDone) {
						spawnedBeforeDrainDone = true;
					}
					const child = fakeEngineProcess();
					setTimeout(() => {
						child.stdout.emit(
							"data",
							`MINNEX_READY ${JSON.stringify({ app: "photos", url: engineUrl, tokenFile })}\n`,
						);
					}, 10);
					return child as never;
				},
			},
			fetchImpl: engine.fetchImpl as never,
			retryDelayMs: 5,
		});

		await eventually(
			() => drainStarted && createdWindows.length === 1,
			"drain in flight with initial window",
		);
		assert.equal(spawnCalls, 0, "sidecar must not spawn while drain is in flight");

		// Close the first window and immediately trigger macOS activate (reopen).
		createdWindows[0].closeWindow();
		desktop.appHandlers.get("activate")?.();
		await eventually(
			() => createdWindows.length === 2,
			"reopened window created",
		);
		assert.equal(
			spawnCalls,
			0,
			"focusOrReopenWindow must NOT spawn the sidecar before carried-service drain completes",
		);

		// Finish the carried-service drain; now the reopened window spawns the sidecar once and loads the app.
		releaseDrain();
		await launchPromise;
		await eventually(
			() => desktop.shown.appUrls.some((url) => url.startsWith(engineUrl)),
			"reopened window loads app after drain completes",
		);
		assert.equal(spawnedBeforeDrainDone, false);
		assert.equal(spawnCalls, 1);

		// Case 2: Carried-service upgrade failure surfaces on start.html without launching the sidecar,
		// and clicking Try again retries cleanly and succeeds.
		let installAttempt = 0;
		let retrySpawns = 0;
		const retryEngine = fakeEngine({ up: true });
		const retryDesktop = fakeElectron();

		await launchElectronDesktop({
			electron: retryDesktop.electron as never,
			platform: "darwin",
			env,
			resourcesDir,
			servicesDir,
			installCarriedServicesImpl: async () => {
				installAttempt += 1;
				if (installAttempt === 1) {
					throw new Error(
						"Timed out after 70000 ms waiting for running node to exit",
					);
				}
				return { installed: [], skipped: false, servicesDir };
			},
			childProcess: {
				spawn() {
					retrySpawns += 1;
					const child = fakeEngineProcess();
					setTimeout(() => {
						child.stdout.emit(
							"data",
							`MINNEX_READY ${JSON.stringify({ app: "photos", url: engineUrl, tokenFile })}\n`,
						);
					}, 10);
					return child as never;
				},
			},
			fetchImpl: retryEngine.fetchImpl as never,
			retryDelayMs: 5,
		});

		assert.equal(installAttempt, 1);
		assert.equal(
			retrySpawns,
			0,
			"sidecar must NOT launch when carried-service upgrade fails",
		);
		const failureQuery = retryDesktop.shown.pages.find(
			(q) => q.state === "failed",
		);
		assert.ok(
			failureQuery,
			"start.html must show failed state when carried-service upgrade fails",
		);
		assert.equal(failureQuery.reason, "Shared services could not be updated.");
		assert.match(failureQuery.detail ?? "", /Timed out after 70000 ms/);

		// Trigger Try again on the failed start page.
		const prevented = retryDesktop.navigate(
			`${pathToFileURL(startPagePath()).href}?action=retry`,
		);
		assert.equal(prevented, true);
		await eventually(
			() => retryDesktop.shown.appUrls.some((url) => url.startsWith(engineUrl)),
			"Try again retries carried-service upgrade, spawns sidecar, and loads the app",
		);
		assert.equal(installAttempt, 2);
		assert.equal(retrySpawns, 1);

		// Case 3: Remote startup switching to local mode (switchToLocalAndOpen via ?action=remote-use-local)
		// with a carried-services bundle must also drain/install before spawning the sidecar.
		const remoteFile = join(scratch, "remote-connection.json");
		writeFileSync(
			remoteFile,
			JSON.stringify({
				format: "minnex.remote-connection/2",
				mode: "remote",
				remote: {
					url: "https://remote.example.test:8443/photos/",
					friendlyName: "Home Server",
					certPinSha256: "b".repeat(64),
					credential: {
						scheme: "electron-safeStorage-v1",
						ciphertextBase64: Buffer.from("sealed-remote-token", "utf8").toString("base64"),
					},
				},
			}),
			"utf8",
		);
		let releaseSwitchDrain: () => void = () => {};
		let switchDrainStarted = false;
		let switchDrainDone = false;
		let switchSpawns = 0;
		let switchSpawnedEarly = false;
		const switchEngine = fakeEngine({ up: true });
		const switchDesktop = fakeElectron();
		const switchLaunch = launchElectronDesktop({
			electron: switchDesktop.electron as never,
			platform: "darwin",
			env,
			resourcesDir,
			servicesDir,
			remoteConnectionFile: remoteFile,
			remoteRetryIntervalMs: 60_000,
			remoteTimeoutMs: 50,
			remoteProbe: async () => ({
				ok: false,
				reason: "unreachable",
				reasonCode: "offline",
			}),
			installCarriedServicesImpl: async () => {
				switchDrainStarted = true;
				await new Promise<void>((resolvePromise) => {
					releaseSwitchDrain = resolvePromise;
				});
				switchDrainDone = true;
				return { installed: [], skipped: false, servicesDir };
			},
			childProcess: {
				spawn() {
					switchSpawns += 1;
					if (!switchDrainDone) {
						switchSpawnedEarly = true;
					}
					const child = fakeEngineProcess();
					setTimeout(() => {
						child.stdout.emit(
							"data",
							`MINNEX_READY ${JSON.stringify({ app: "photos", url: engineUrl, tokenFile })}\n`,
						);
					}, 10);
					return child as never;
				},
			},
			fetchImpl: switchEngine.fetchImpl as never,
			retryDelayMs: 5,
		});
		try {
			await switchLaunch;
			assert.equal(switchSpawns, 0, "remote mode starts zero local sidecars");
			assert.equal(
				switchDesktop.navigate(
					`${pathToFileURL(startPagePath()).href}?action=remote-use-local`,
				),
				true,
			);
			await eventually(
				() => switchDrainStarted,
				"switchToLocalAndOpen starts carried-service upgrade",
			);
			assert.equal(
				switchSpawns,
				0,
				"switchToLocalAndOpen must NOT spawn the sidecar while carried-service drain is in flight",
			);
			releaseSwitchDrain();
			await eventually(
				() => switchDesktop.shown.appUrls.some((url) => url.startsWith(engineUrl)),
				"switchToLocalAndOpen opens local app after carried-service drain completes",
			);
			assert.equal(switchSpawnedEarly, false);
			assert.equal(switchSpawns, 1);
		} finally {
			releaseSwitchDrain();
		}

		// Case 4: --minnex-services=uninstall exits non-zero (1) when a managed service remains kept on disk.
		const partialServicesDir = join(scratch, "PartialServices");
		const partialAppsDir = join(scratch, "PartialApps");
		mkdirSync(join(partialServicesDir, "node"), { recursive: true });
		mkdirSync(partialAppsDir, { recursive: true });
		writeFileSync(
			join(partialServicesDir, "minnex-services.json"),
			JSON.stringify({ format: "minnex.services-folder/1" }),
			"utf8",
		);
		writeFileSync(
			join(partialServicesDir, "node", "minnex-node"),
			"binary-0.8.12",
			"utf8",
		);
		writeFileSync(
			join(partialServicesDir, "node", "service.json"),
			JSON.stringify({
				format: SERVICE_MANIFEST_FORMAT,
				app: "node",
				version: "0.8.12",
				command: "minnex-node",
				args: [],
			}),
			"utf8",
		);
		// Corrupt app record causes uninstallCarriedServices to keep `node` rather than deleting under an unknown state.
		writeFileSync(join(partialAppsDir, "node.json"), "{corrupt", "utf8");
		let cliUninstallExit: number | null = null;
		const cliUninstall = await launchElectronDesktop({
			electron: fakeElectron().electron as never,
			argv: ["minnex-photos", "--minnex-services=uninstall"],
			servicesDir: partialServicesDir,
			env: {
				...env,
				MINNEX_APPS_DIR: partialAppsDir,
			},
			exitProcess: (code: number) => {
				cliUninstallExit = code;
			},
		});
		assert.equal(cliUninstallExit, 1);
		assert.equal(cliUninstall.exitCode, 1);
		assert.deepEqual(cliUninstall.servicesResult?.kept, ["node"]);
		assert.match(
			cliUninstall.servicesResult?.keptReasons?.node ?? "",
			/not valid JSON/i,
		);
	} finally {
		releaseDrain();
		cleanup();
		rmSync(scratch, { recursive: true, force: true });
	}
});
