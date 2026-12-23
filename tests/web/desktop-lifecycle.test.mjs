import assert from "node:assert/strict";
import { EventEmitter } from "node:events";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";

import { launchElectronDesktop } from "../../apps/desktop/src/main/desktop-main.mjs";

function createFakeElectron({ singleInstance = true } = {}) {
	const appHandlers = new Map();
	const windows = [];
	const ipcHandlers = new Map();
	let quits = 0;
	let appFocusCalls = 0;

	class FakeBrowserWindow {
		constructor() {
			this.events = new Map();
			this.webEvents = new Map();
			this.urls = [];
			this.files = [];
			this.minimized = false;
			this.destroyed = false;
			this.shown = 0;
			this.focused = 0;
			this.restored = 0;
			this.webContents = {
				mainFrame: { id: 1 },
				on: (name, fn) => {
					const list = this.webEvents.get(name) ?? [];
					list.push(fn);
					this.webEvents.set(name, list);
				},
				setWindowOpenHandler: () => undefined,
				getURL: () => this.urls.at(-1) ?? "",
				session: {
					setCertificateVerifyProc: () => undefined,
					cookies: { set: async () => undefined },
				},
			};
			windows.push(this);
		}
		on(name, fn) {
			const list = this.events.get(name) ?? [];
			list.push(fn);
			this.events.set(name, list);
		}
		isMinimized() {
			return this.minimized;
		}
		isDestroyed() {
			return this.destroyed;
		}
		restore() {
			this.minimized = false;
			this.restored += 1;
		}
		show() {
			this.shown += 1;
		}
		focus() {
			this.focused += 1;
		}
		async loadURL(url) {
			this.urls.push(url);
		}
		async loadFile(file) {
			this.files.push(file);
		}
		close() {
			this.destroyed = true;
			for (const fn of this.events.get("closed") ?? []) {
				fn();
			}
		}
	}

	const electron = {
		BrowserWindow: FakeBrowserWindow,
		app: {
			whenReady: async () => undefined,
			on: (name, fn) => {
				const list = appHandlers.get(name) ?? [];
				list.push(fn);
				appHandlers.set(name, list);
			},
			requestSingleInstanceLock: () => singleInstance,
			quit: () => {
				quits += 1;
			},
			focus: () => {
				appFocusCalls += 1;
			},
			commandLine: { appendSwitch: () => undefined },
			setPath: () => undefined,
		},
		ipcMain: {
			handle: (channel, fn) => ipcHandlers.set(channel, fn),
			removeHandler: (channel) => ipcHandlers.delete(channel),
		},
		dialog: { showOpenDialog: async () => ({ canceled: true, filePaths: [] }) },
		shell: { openExternal: async () => undefined },
		Menu: { buildFromTemplate: (t) => t, setApplicationMenu: () => undefined },
	};

	const emitApp = (name, ...args) => {
		for (const fn of appHandlers.get(name) ?? []) {
			fn(...args);
		}
	};

	return {
		electron,
		windows,
		ipcHandlers,
		emitApp,
		get quits() {
			return quits;
		},
		get appFocusCalls() {
			return appFocusCalls;
		},
	};
}

function createFakeSidecar(tmp) {
	const tokenFile = path.join(tmp, "launch-token");
	fs.writeFileSync(tokenFile, "fake-local-token\n", "utf8");
	const spawned = [];
	const childProcess = {
		spawn: () => {
			const child = new EventEmitter();
			child.pid = 40000 + spawned.length;
			child.stdout = new EventEmitter();
			child.stderr = new EventEmitter();
			child.kills = 0;
			child.kill = () => {
				child.kills += 1;
				child.emit("exit", 0, null);
				return true;
			};
			spawned.push(child);
			queueMicrotask(() => {
				child.stdout.emit(
					"data",
					`MINNEX_READY ${JSON.stringify({
						app: "photos",
						url: "http://127.0.0.1:41999",
						tokenFile,
					})}\n`,
				);
			});
			return child;
		},
	};
	const shutdownCalls = [];
	const fetchImpl = async (url, init) => {
		const target = String(url);
		if (target.endsWith("/api/app/runtime/shutdown")) {
			shutdownCalls.push({ url: target, method: init?.method ?? "GET" });
			const latest = spawned.at(-1);
			if (latest) {
				latest.emit("exit", 0, null);
			}
			return new Response(JSON.stringify({ ok: true }), { status: 200 });
		}
		if (target.endsWith("/health") || target.endsWith("/api/health")) {
			return new Response(JSON.stringify({ status: "ok" }), { status: 200 });
		}
		return new Response("<!doctype html><title>Minnex Photos</title>", {
			status: 200,
			headers: { "content-type": "text/html" },
		});
	};
	return { childProcess, fetchImpl, spawned, shutdownCalls };
}

function prepareFakeResources(tmp, platform) {
	const sidecarDir = path.join(tmp, "sidecar");
	fs.mkdirSync(sidecarDir, { recursive: true });
	const binName = platform === "win32" ? "minnex-photos.exe" : "minnex-photos";
	fs.writeFileSync(path.join(sidecarDir, binName), "stub", "utf8");
}

test("macOS window close keeps engine alive, Dock activate reopens the window, and Quit shuts down cleanly", async () => {
	const tmp = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-mac-lifecycle-"));
	try {
		prepareFakeResources(tmp, "darwin");
		const desktop = createFakeElectron();
		const sidecar = createFakeSidecar(tmp);
		const appRoot = path.resolve("apps/desktop");

		await launchElectronDesktop({
			electron: desktop.electron,
			platform: "darwin",
			appRoot,
			isPackaged: true,
			resourcesDir: tmp,
			childProcess: sidecar.childProcess,
			fetchImpl: sidecar.fetchImpl,
			env: {
				MINNEX_HOME: path.join(tmp, "home"),
				MINNEX_LOCAL_ROOT: path.join(tmp, "local"),
			},
			startTimeoutMs: 2000,
			retryDelayMs: 10,
		});

		assert.equal(desktop.windows.length, 1);
		assert.equal(sidecar.spawned.length, 1);
		assert.equal(
			desktop.windows[0].urls.at(-1),
			"http://127.0.0.1:41999/",
			"initial window loads local app URL",
		);

		// Close the window on macOS: app stays in Dock and engine stays running.
		desktop.windows[0].close();
		desktop.emitApp("window-all-closed");
		assert.equal(desktop.quits, 0, "macOS must not quit on window-all-closed");
		assert.equal(
			sidecar.shutdownCalls.length,
			0,
			"macOS must keep local engine running when window closes",
		);
		assert.equal(sidecar.spawned[0].kills, 0);

		// Click Dock icon (activate): recreates window and reloads running engine without respawning sidecar.
		desktop.emitApp("activate");
		await new Promise((r) => setTimeout(r, 30));
		assert.equal(desktop.windows.length, 2, "activate recreates closed window");
		assert.equal(
			sidecar.spawned.length,
			1,
			"reopening window reuses already-running sidecar",
		);
		assert.equal(
			desktop.windows[1].urls.at(-1),
			"http://127.0.0.1:41999/",
			"reopened window loads running local app",
		);
		assert.ok(desktop.appFocusCalls >= 1, "macOS activate steals focus cleanly");

		// Minimized window on activate restores and focuses without creating a third window.
		desktop.windows[1].minimized = true;
		desktop.emitApp("activate");
		assert.equal(desktop.windows.length, 2);
		assert.equal(desktop.windows[1].restored, 1);
		assert.equal(desktop.windows[1].minimized, false);

		// Quit (Cmd+Q / Dock Quit) shuts down engine cleanly and exits once.
		let prevented = 0;
		desktop.emitApp("before-quit", {
			preventDefault: () => {
				prevented += 1;
			},
		});
		await new Promise((r) => setTimeout(r, 30));
		assert.equal(prevented, 1);
		assert.equal(sidecar.shutdownCalls.length, 1);
		assert.equal(desktop.quits, 1);

		// Activate during shutdown must not reopen a new window.
		desktop.windows[1].close();
		desktop.emitApp("activate");
		assert.equal(desktop.windows.length, 2);
	} finally {
		fs.rmSync(tmp, { recursive: true, force: true });
	}
});

test("Windows and Linux quit on window-all-closed and restore minimized window on second-instance", async () => {
	for (const platform of ["win32", "linux"]) {
		const tmp = fs.mkdtempSync(path.join(os.tmpdir(), `minnex-${platform}-lifecycle-`));
		try {
			prepareFakeResources(tmp, platform);
			const desktop = createFakeElectron();
			const sidecar = createFakeSidecar(tmp);
			const appRoot = path.resolve("apps/desktop");

			await launchElectronDesktop({
				electron: desktop.electron,
				platform,
				appRoot,
				isPackaged: true,
				resourcesDir: tmp,
				childProcess: sidecar.childProcess,
				fetchImpl: sidecar.fetchImpl,
				env: {
					MINNEX_HOME: path.join(tmp, "home"),
					MINNEX_LOCAL_ROOT: path.join(tmp, "local"),
				},
				startTimeoutMs: 2000,
				retryDelayMs: 10,
			});

			assert.equal(desktop.windows.length, 1);

			// Second launch restores minimized window and focuses it.
			desktop.windows[0].minimized = true;
			desktop.emitApp("second-instance");
			assert.equal(desktop.windows[0].restored, 1);
			assert.equal(desktop.windows[0].minimized, false);
			assert.ok(desktop.windows[0].focused >= 2);

			// Closing the window quits the app on Windows and Linux.
			desktop.windows[0].close();
			desktop.emitApp("window-all-closed");
			assert.equal(desktop.quits, 1, `${platform} quits on window-all-closed`);
		} finally {
			fs.rmSync(tmp, { recursive: true, force: true });
		}
	}
});
