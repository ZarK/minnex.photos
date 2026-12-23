#!/usr/bin/env node
try {
	const { app, protocol } = require("electron");
	if (
		app?.isPackaged &&
		typeof protocol?.registerSchemesAsPrivileged === "function"
	) {
		protocol.registerSchemesAsPrivileged([
			{ scheme: "minnex-shell", privileges: { standard: true, secure: true } },
		]);
	}
} catch {
	// Non-Electron invocation (for example contract check).
}

import("./desktop-main.mjs")
	.then(({ launchElectronDesktop }) => launchElectronDesktop())
	.catch((error) => {
		console.error(error);
		process.exitCode = 1;
	});
