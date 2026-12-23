// The sheets for photos chosen anywhere open over pages that never loaded the styles of Tidy: they load them
// themselves, once, and wait for them so a sheet never shows unstyled.
import { appUrl } from "../engine/base-path.mjs";

const pending = new Map();

/** Loads a stylesheet unless the page has it already; resolves when it is there (or failed: the sheet still works). */
export function ensureStyles(href) {
	const resolved = appUrl(href);
	if (!pending.has(resolved)) {
		const present = [...document.querySelectorAll('link[rel="stylesheet"]')].find((link) => new URL(link.href, location.href).pathname === resolved);
		pending.set(resolved, present ? Promise.resolve() : new Promise((resolve) => {
			const link = document.createElement("link");
			link.rel = "stylesheet";
			link.href = resolved;
			link.onload = link.onerror = () => resolve();
			document.head.append(link);
		}));
	}
	return pending.get(resolved);
}
