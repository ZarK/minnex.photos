// Narrow sandboxed preload bridge for Minnex Photos desktop windows.
// Exposes window.minnexDesktop.{pickFolder, openApiReference} ONLY on the local loopback origin
// (http://127.0.0.1:<port> or pinned loopback TLS https://127.0.0.1:<port> outside /photos/).
// Remote https:// origins and non-loopback hosts receive zero preload APIs, and the main process
// re-verifies the sender frame, origin, and local mode before acting.
"use strict";

const { contextBridge, ipcRenderer } = require("electron");

const isLocalLoopbackOrigin =
	typeof location !== "undefined" &&
	location.hostname === "127.0.0.1" &&
	(location.protocol === "http:" ||
		(location.protocol === "https:" &&
			!String(location.pathname ?? "").startsWith("/photos/")));

if (isLocalLoopbackOrigin) {
	contextBridge.exposeInMainWorld(
		"minnexDesktop",
		Object.freeze({
			pickFolder: (options) => {
				const title =
					options && typeof options.title === "string"
						? options.title.slice(0, 120)
						: undefined;
				return ipcRenderer.invoke(
					"minnex-desktop:pick-folder",
					title ? { title } : {},
				);
			},
			openApiReference: (options) => {
				const target =
					options &&
					(options.target === "browser" || options.target === "window")
						? options.target
						: "window";
				return ipcRenderer.invoke("minnex-desktop:open-api-reference", {
					target,
				});
			},
			setTheme: (theme) => {
				const normalized =
					theme === "light" || theme === "dark" ? theme : "system";
				return ipcRenderer.invoke("minnex-desktop:set-theme", {
					theme: normalized,
				});
			},
			onThemeChange: (listener) => {
				if (typeof listener !== "function") {
					return () => undefined;
				}
				const handler = (_event, theme) => {
					const normalized =
						theme === "light" || theme === "dark" ? theme : "system";
					listener(normalized);
				};
				ipcRenderer.on("minnex-desktop:theme-changed", handler);
				return () => {
					ipcRenderer.removeListener("minnex-desktop:theme-changed", handler);
				};
			},
		}),
	);
}
