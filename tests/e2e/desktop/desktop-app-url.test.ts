import assert from "node:assert/strict";
import test from "node:test";

import { keepWindowOnEngine, resolveEngineAppUrl } from "../../../apps/desktop/src/main/desktop-main.mjs";

const env = { MINNEX_SIDECAR_URL: "http://127.0.0.1:44741" };

test("the desktop window loads the app the engine serves", async () => {
	const url = await resolveEngineAppUrl({
		env,
		fetchImpl: async () => ({ ok: true, headers: new Headers({ "content-type": "text/html; charset=utf-8" }) }),
	});
	assert.equal(url, "http://127.0.0.1:44741/");
});

test("an engine that does not serve the app, or does not answer, gives no app address", async () => {
	const json = await resolveEngineAppUrl({ env, fetchImpl: async () => ({ ok: false, headers: new Headers({ "content-type": "application/json" }) }) });
	const down = await resolveEngineAppUrl({ env, fetchImpl: async () => { throw new Error("refused"); } });
	assert.equal(json, null);
	assert.equal(down, null);
});

test("the window stays on the engine: links elsewhere open outside, side buttons move through history", () => {
	const listeners: Record<string, (...args: unknown[]) => void> = {};
	let openHandler: ((details: { url: string }) => { action: string }) | undefined;
	const opened: string[] = [];
	const moves: string[] = [];
	const window = {
		on: (name: string, listener: (...args: unknown[]) => void) => { listeners[name] = listener; },
		webContents: {
			setWindowOpenHandler: (handler: (details: { url: string }) => { action: string }) => { openHandler = handler; },
			on: (name: string, listener: (...args: unknown[]) => void) => { listeners[`web:${name}`] = listener; },
			navigationHistory: {
				canGoBack: () => true,
				canGoForward: () => true,
				goBack: () => moves.push("back"),
				goForward: () => moves.push("forward"),
			},
		},
	};
	keepWindowOnEngine(window, "http://127.0.0.1:44741/", { openExternal: (url: string) => opened.push(url) });

	assert.deepEqual(openHandler?.({ url: "https://www.openstreetmap.org/copyright" }), { action: "deny" });
	assert.deepEqual(opened, ["https://www.openstreetmap.org/copyright"]);

	let prevented = false;
	listeners["web:will-navigate"]({ preventDefault: () => { prevented = true; } }, "https://example.com/");
	assert.equal(prevented, true);
	prevented = false;
	listeners["web:will-navigate"]({ preventDefault: () => { prevented = true; } }, "http://127.0.0.1:44741/photo/m1");
	assert.equal(prevented, false, "the app's own addresses stay in the window");

	listeners["app-command"]({}, "browser-backward");
	listeners["app-command"]({}, "browser-forward");
	assert.deepEqual(moves, ["back", "forward"]);
});
