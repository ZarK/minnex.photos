import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

/** Narrow IPC channel used by the sandboxed folder-picker preload bridge. */
export const FOLDER_PICKER_CHANNEL = "minnex-desktop:pick-folder";

/** Narrow IPC channel used to open the Local API Reference in a separate window or system browser. */
export const API_REFERENCE_CHANNEL = "minnex-desktop:open-api-reference";

const moduleDir = dirname(fileURLToPath(import.meta.url));

/** Absolute path to the sandboxed shell preload script. */
export function shellPreloadPath() {
	return join(moduleDir, "shell-preload.cjs");
}

/**
 * Returns true only when `url` is on the active local loopback origin (`http://127.0.0.1:<localPort>`
 * or pinned loopback TLS `https://127.0.0.1:<localPort>` outside the `/photos/` remote gateway subpath).
 * Rejects remote https:// URLs, other ports, other hostnames, and non-HTTP schemes.
 */
export function isAllowedLocalAppUrl(rawUrl, localPort) {
	if (typeof rawUrl !== "string" || !Number.isInteger(localPort) || localPort < 1 || localPort > 65535) {
		return false;
	}
	try {
		const parsed = new URL(rawUrl);
		if (parsed.hostname !== "127.0.0.1" || parsed.port !== String(localPort)) {
			return false;
		}
		if (parsed.protocol === "http:") {
			return true;
		}
		return parsed.protocol === "https:" && !parsed.pathname.startsWith("/photos/");
	} catch {
		return false;
	}
}

function sanitizeDialogTitle(value) {
	if (typeof value !== "string") {
		return undefined;
	}
	const cleaned = value.replace(/[\x00-\x1f\x7f]/g, "").trim();
	return cleaned.length > 0 ? cleaned.slice(0, 120) : undefined;
}

/**
 * Handles an IPC request for the native OS folder chooser (`dialog.showOpenDialog`).
 * Permits invocation ONLY from the main frame of the parent BrowserWindow on `http://127.0.0.1:<localPort>`.
 */
export async function handlePickFolderRequest(context, request) {
	if (context.localPort === null || context.window === null || context.windowDestroyed) {
		throw new Error("Folder picker is only available in local mode.");
	}
	if (request.sender !== context.windowWebContents) {
		throw new Error("Folder picker request did not originate from the app window.");
	}
	if (request.isMainFrame === false) {
		throw new Error("Folder picker is not available from embedded frames.");
	}
	if (!isAllowedLocalAppUrl(request.senderFrameUrl, context.localPort)) {
		throw new Error("Folder picker is only available from the local app origin.");
	}
	const title = sanitizeDialogTitle(request.options?.title);
	const dialogOptions = title
		? { title, properties: ["openDirectory", "createDirectory"] }
		: { properties: ["openDirectory", "createDirectory"] };
	const result = await context.showOpenDialog(context.window, dialogOptions);
	if (result?.canceled || !Array.isArray(result?.filePaths) || !result.filePaths[0]) {
		return null;
	}
	return result.filePaths[0];
}

/**
 * Handles an IPC request to open the Local API Reference in a dedicated secondary window or the system browser.
 * Permits invocation ONLY from the main frame of the parent BrowserWindow on the active local loopback origin.
 */
export async function handleOpenApiReferenceRequest(context, request) {
	if (context.localPort === null || context.window === null || context.windowDestroyed) {
		throw new Error("Local API Reference bridge is only available in local mode.");
	}
	if (request.sender !== context.windowWebContents) {
		throw new Error("Local API Reference request did not originate from the app window.");
	}
	if (request.isMainFrame === false) {
		throw new Error("Local API Reference bridge is not available from embedded frames.");
	}
	if (!isAllowedLocalAppUrl(request.senderFrameUrl, context.localPort)) {
		throw new Error("Local API Reference bridge is only available from the local app origin.");
	}
	const target = request.options?.target === "browser" ? "browser" : "window";
	return target === "browser"
		? context.openInBrowser()
		: context.openInWindow();
}
