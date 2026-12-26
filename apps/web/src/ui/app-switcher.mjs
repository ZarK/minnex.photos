// Minnex App Switcher: pixel-identical corner trigger (Photos W1.27 framed-mountain mark) and
// elevated popover (with canonical W1.27 Minnex Master M footer mark) across every modality.
import { esc } from "./format.mjs";

const FALLBACK_APPS = Object.freeze([
	Object.freeze({
		id: "photos",
		name: "Minnex Photos",
		version: "",
		running: true,
		current: true,
		gatewayPath: "/photos/",
		canOpenLocally: false,
	}),
]);

export const SUITE_APP_PIGMENTS = Object.freeze({
	photos: "#a9761b",
	study: "#95421d",
	health: "#a53f5b",
	conversations: "#1f5b73",
	finance: "#3f7059",
	calendar: "#6a7043",
	studio: "#3f4e8c",
	contacts: "#3b6a9a",
});

// Exact canonical W1.27 suite app glyph paths from minnex.app/src/icons.mjs (24x24 optical grid).
const SUITE_APP_GLYPH_INNER = Object.freeze({
	photos:
		'<circle cx="2.5" cy="16.4" r="0.62" fill="currentColor"/>'
		+ '<path d="M2.5 16.4 L8.6 11.6 C11.4 9.6 11.6 6.6 8.6 6.6 C5.6 6.6 5.8 9.6 8.6 11.6 L12.2 15 L15 12.3 L21.5 16.7 V17.2 Q21.5 19.8 18.9 19.8 H5.1 Q2.5 19.8 2.5 17.2 V6.6 Q2.5 4 5.1 4 H18.9 Q21.5 4 21.5 6.6 V10.9" fill="none" stroke="currentColor" stroke-width="1.25" stroke-linecap="round" stroke-linejoin="round"/>'
		+ '<circle cx="21.5" cy="13.6" r="1.4" fill="#a9761b"/>',
	study:
		'<path d="M12.13 4.31 V19.28 M12.13 4.31 C13.7 2.9 16.6 2.2 19.2 2.3 C21.3 2.4 23 2.8 23.3 3.6 V15.2 M12.13 4.31 C10.6 2.9 7.6 2.2 5.2 2.3 C2.9 2.4 1 3 0.5 3.9 V17.68 C4.6 17.3 9.6 17.8 12.13 19.28 C14.5 20.2 14.4 22.7 12.13 22.7 C9.9 22.7 9.8 20.2 12.13 19.28 C14.4 17.8 18.2 17.4 20.38 17.81" fill="none" stroke="currentColor" stroke-width="1.25" stroke-linecap="round" stroke-linejoin="round"/>'
		+ '<circle cx="23.03" cy="18.34" r="1.4" fill="#95421d"/>',
	health:
		'<circle cx="2" cy="16" r="0.62" fill="currentColor"/>'
		+ '<path d="M2 16 H5 L6.6 13.4 L8.4 18.6 L11 14.6 C12.6 12.4 15.4 10.2 15.4 7.8 C15.4 6 14.2 5 12.9 5 C11.9 5 11.2 5.6 11 6.6 C10.8 5.6 10.1 5 9.1 5 C7.8 5 6.6 6 6.6 7.8 C6.6 10.2 9.4 12.4 11 14.6 L13.4 18.4 L14.8 16 H17.58" fill="none" stroke="currentColor" stroke-width="1.25" stroke-linecap="round" stroke-linejoin="round"/>'
		+ '<circle cx="20.28" cy="16" r="1.4" fill="#a53f5b"/>',
	conversations:
		'<circle cx="13.4" cy="15.5" r="0.62" fill="currentColor"/>'
		+ '<path d="M13.4 15.5 H9 Q4.8 15.5 4.8 11.3 V8.2 C4.8 4.4 4.3 2.4 2.9 2.4 C1.1 2.4 0.9 5.1 2.5 5.7 C3.6 6.1 5.5 5.5 7.6 5.5 H16.8 Q21 5.5 21 9.7 V11.3 Q21 15.5 16.8 15.5 H16.4 L18.08 18.02" fill="none" stroke="currentColor" stroke-width="1.25" stroke-linecap="round" stroke-linejoin="round"/>'
		+ '<circle cx="19.58" cy="20.26" r="1.4" fill="#1f5b73"/>',
	finance:
		'<path d="M16.2 7.6 L17.6 4.8 L18.6 8.8 C19.4 9.6 20 10.4 20.4 11.4 H21.6 Q22.4 11.4 22.4 12.2 V14.2 Q22.4 15 21.6 15 H20.2 C19.8 16 19 16.9 18 17.6 V20 Q18 20.8 17.2 20.8 H15.8 Q15 20.8 15 20 V18.8 C13.6 19.2 11.4 19.4 9.4 19 V20 Q9.4 20.8 8.6 20.8 H7.2 Q6.4 20.8 6.4 20 V17.4 C4.6 16.2 3.6 14.4 3.6 12.4 C3.6 10.4 2.9 7.9 1.4 8 C-0.1 8.2 -0.3 10.4 1.2 11.1 C2.6 11.7 3.8 10.6 4.8 9.4" fill="none" stroke="currentColor" stroke-width="1.25" stroke-linecap="round" stroke-linejoin="round"/>'
		+ '<path d="M4.8 9.4 C6.2 7.6 8.2 6.6 11 6.6" fill="none" stroke="currentColor" stroke-width="1.25" stroke-linecap="round" stroke-linejoin="round" stroke-dasharray="4.34 999"/>'
		+ '<path d="M16.2 7.6 C15 7 13.2 6.6 11 6.6" fill="none" stroke="currentColor" stroke-width="1.25" stroke-linecap="round" stroke-linejoin="round" stroke-dasharray="2.62 999"/>'
		+ '<circle cx="11" cy="6.6" r="1.4" fill="#3f7059"/>',
	calendar:
		'<path d="M3.6 7.8 V5.8 Q3.6 3.4 6 3.4 H18 Q20.4 3.4 20.4 5.8 V7.8 H3.6 V18.6 Q3.6 21 6 21 H18 Q20.4 21 20.4 18.6 V7.8 M6.8 11.8 C7 10 8.4 9.2 10 9.2 C11.8 9.2 13.2 10.4 13 12 C12.8 13.6 10.6 14.6 8.8 16 C7.4 17.1 5.8 18 5.4 16.8 C5 15.2 6.8 14.2 8.4 14.8 C9.8 15.4 10.3 16.4 11.08 16.4" fill="none" stroke="currentColor" stroke-width="1.25" stroke-linecap="round" stroke-linejoin="round"/>'
		+ '<circle cx="13.78" cy="16.42" r="1.4" fill="#6a7043"/>',
	studio:
		'<path d="M12 2.6 V4.8 M6.0 4.8 H18.0 Q19.4 4.8 19.4 6.2 V14.8 H4.6 V6.2 Q4.6 4.8 6.0 4.8 M3.2 14.8 H20.8 M8.2 14.8 L6.2 20.6 M15.8 14.8 L16.82 17.64 M7.6 12.0 C9.8 12.2 14.0 10.6 14.0 8.3 C14.0 6.7 10.0 6.7 10.0 8.3 C10.0 10.6 13.8 11.9 16.4 11.5" fill="none" stroke="currentColor" stroke-width="1.25" stroke-linecap="round" stroke-linejoin="round"/>'
		+ '<circle cx="17.7" cy="20.24" r="1.4" fill="#3f4e8c"/>',
	contacts:
		'<circle cx="3.8" cy="19.6" r="0.62" fill="currentColor"/>'
		+ '<path d="M3.8 19.6 C3.8 14.8 7.6 13.0 12.0 12.4 C15.2 11.6 16.0 9.0 15.8 6.8 C15.6 4.4 14.0 3.2 12.0 3.2 C10.0 3.2 8.4 4.4 8.2 6.8 C8.0 9.0 8.8 11.6 12.0 12.4 C15.6 12.9 18.6 14.3 19.5 16.8" fill="none" stroke="currentColor" stroke-width="1.25" stroke-linecap="round" stroke-linejoin="round"/>'
		+ '<circle cx="20.1" cy="19.5" r="1.4" fill="#3b6a9a"/>',
});

/** Canonical W1.27 Minnex Photos framed-mountain app mark for the corner switcher trigger. */
export function photosAppMarkSvg(size = 24) {
	return `<svg viewBox="0 0 24 24" width="${size}" height="${size}" aria-hidden="true">`
		+ '<circle cx="2.5" cy="16.4" r="0.62" fill="currentColor"/>'
		+ '<path d="M2.5 16.4 L8.6 11.6 C11.4 9.6 11.6 6.6 8.6 6.6 C5.6 6.6 5.8 9.6 8.6 11.6 L12.2 15 L15 12.3 L21.5 16.7 V17.2 Q21.5 19.8 18.9 19.8 H5.1 Q2.5 19.8 2.5 17.2 V6.6 Q2.5 4 5.1 4 H18.9 Q21.5 4 21.5 6.6 V10.9" fill="none" stroke="currentColor" stroke-width="1.25" stroke-linecap="round" stroke-linejoin="round"/>'
		+ '<circle cx="21.5" cy="13.6" r="1.4" class="msw-photos-dot"/>'
		+ "</svg>";
}

/** Canonical W1.27 Master M trail mark — identical across every Minnex app (always terracotta waypoint). */
export function minnexMasterMarkSvg(size = 18, strokeWidth = size <= 18 ? 1.35 : 1.25) {
	return `<svg viewBox="0 0 24 24" width="${size}" height="${size}" aria-hidden="true">`
		+ '<circle cx="5" cy="19.5" r="0.62" fill="currentColor"/>'
		+ `<path d="M5 19.5 V7.2 C5 5.4 6.2 4.6 7.4 6 L13.6 14 C14.6 15.5 14.05 17 12 17 C9.95 17 9.4 15.5 10.4 14 L16.6 6 C17.8 4.6 19 5.4 19 7.2 V16" fill="none" stroke="currentColor" stroke-width="${strokeWidth}" stroke-linecap="round" stroke-linejoin="round"/>`
		+ '<circle cx="19" cy="18.48" r="1.35" class="msw-mark-dot"/>'
		+ "</svg>";
}

/** Canonical W1.27 inline SVG glyph for a Minnex suite app inside the switcher's 32x32 tile. */
export function suiteAppGlyphSvg(appId, size = 20) {
	const key = String(appId ?? "").trim().toLowerCase();
	const inner = SUITE_APP_GLYPH_INNER[key];
	if (!inner) {
		return `<svg viewBox="0 0 24 24" width="${size}" height="${size}" aria-hidden="true">`
			+ '<circle cx="5" cy="19.5" r="0.62" fill="currentColor"/>'
			+ '<path d="M5 19.5 V7.2 C5 5.4 6.2 4.6 7.4 6 L13.6 14 C14.6 15.5 14.05 17 12 17 C9.95 17 9.4 15.5 10.4 14 L16.6 6 C17.8 4.6 19 5.4 19 7.2 V16" fill="none" stroke="currentColor" stroke-width="1.25" stroke-linecap="round" stroke-linejoin="round"/>'
			+ '<circle cx="19" cy="18.48" r="1.35" fill="#95421d"/>'
			+ "</svg>";
	}
	return `<svg viewBox="-1 -1 26 26" width="${size}" height="${size}" aria-hidden="true">${inner}</svg>`;
}

export function pigmentOfApp(appId) {
	return SUITE_APP_PIGMENTS[String(appId ?? "").trim().toLowerCase()] ?? "#95421d";
}

export function switcherTriggerHtml(slot = "rail") {
	return `<button type="button" class="msw-trigger" data-minnex-switcher="${esc(slot)}" data-testid="minnex-switcher-trigger-${esc(slot)}" aria-label="Minnex apps" aria-haspopup="menu" aria-expanded="false">${photosAppMarkSvg(24)}</button>`;
}

export function subtitleOfApp(app, { viaGateway = false, opening = false } = {}) {
	if (opening) return "Opening…";
	if (app.current) return "Current";
	if (viaGateway) return "Switch app";
	return app.running ? "Running" : "Installed";
}

function safeGatewayPath(app) {
	const raw = typeof app?.gatewayPath === "string" ? app.gatewayPath.trim() : "";
	if (/^\/[a-z][a-z0-9]*\/$/.test(raw)) return raw;
	const id = String(app?.id ?? "").trim().toLowerCase();
	return /^[a-z][a-z0-9]*$/.test(id) ? `/${id}/` : null;
}

function isSafeLoopbackHandoffUrl(url) {
	if (typeof url !== "string" || !url.trim()) return false;
	try {
		const parsed = new URL(url);
		if (parsed.protocol !== "http:") return false;
		if (parsed.hostname !== "127.0.0.1" && parsed.hostname !== "localhost") return false;
		return parsed.pathname === "/auth" && parsed.searchParams.has("code");
	} catch {
		return false;
	}
}

/**
 * Mounts the shared Minnex M App Switcher popover and wires every `[data-minnex-switcher]` trigger.
 * @param {{
 *   appsApi?: { list?: () => Promise<any>, open?: (id: string) => Promise<any> } | null,
 *   onGo?: (path: string) => void,
 *   onStatus?: (message: string) => void,
 *   getArea?: () => string,
 *   navigate?: (url: string) => void,
 *   openWindow?: (url: string) => void,
 * }} [options]
 */
export function mountAppSwitcher(options = {}) {
	const appsApi = options.appsApi ?? null;
	const onGo = typeof options.onGo === "function" ? options.onGo : () => {};
	const getArea = typeof options.getArea === "function" ? options.getArea : () => "library";
	const navigate = typeof options.navigate === "function"
		? options.navigate
		: (url) => { globalThis.location?.assign?.(url); };
	const openWindow = typeof options.openWindow === "function"
		? options.openWindow
		: (url) => {
			const opened = typeof globalThis.window?.open === "function"
				? globalThis.window.open(url, "_blank", "noopener,noreferrer")
				: null;
			if (!opened && !globalThis.minnexDesktop && typeof globalThis.location?.assign === "function") {
				globalThis.location.assign(url);
			}
		};

	if (typeof globalThis.document?.createElement !== "function" || typeof globalThis.document?.body?.append !== "function") {
		return Object.freeze({
			menu: null,
			isOpen: () => false,
			open() {},
			close() {},
			refresh: async () => {},
			destroy() {},
		});
	}

	const menu = document.createElement("div");
	menu.className = "msw-menu";
	menu.setAttribute("role", "menu");
	menu.setAttribute("aria-label", "Minnex apps");
	menu.dataset.testid = "minnex-switcher-menu";
	menu.hidden = true;
	document.body.append(menu);

	let open = false;
	let loading = false;
	let loadedOnce = false;
	let viaGateway = false;
	let remoteViewer = false;
	let computerName = "";
	let apps = [...FALLBACK_APPS];
	let openingId = null;
	let notice = "";
	let activeTrigger = null;
	let loadSeq = 0;

	function syncTriggers() {
		const buttons = document.querySelectorAll?.("[data-minnex-switcher]") ?? [];
		for (const btn of buttons) {
			btn.setAttribute("aria-expanded", String(open));
		}
	}

	function renderMenu() {
		menu.hidden = !open;
		syncTriggers();
		if (!open) return;

		const showSharingLink = !remoteViewer && getArea() !== "setup";
		const rowsHtml = apps.map((app) => {
			const isCurrent = Boolean(app.current);
			const isBusy = openingId === app.id;
			const subtitle = subtitleOfApp(app, { viaGateway, opening: isBusy });
			const pigment = pigmentOfApp(app.id);
			const trail = isCurrent
				? `<span class="msw-current-dot" style="background:${pigment}" aria-hidden="true"></span>`
				: '<span class="msw-chev" aria-hidden="true">›</span>';
			return `<button type="button" role="menuitem" class="msw-item${isCurrent ? " is-current" : ""}${isBusy ? " is-busy" : ""}" data-switcher-app="${esc(app.id)}" data-testid="minnex-switcher-app-${esc(app.id)}"${isCurrent ? ' aria-current="page"' : ""}${isBusy ? " disabled" : ""}>`
				+ `<span class="msw-tile" aria-hidden="true">${suiteAppGlyphSvg(app.id, 20)}</span>`
				+ `<span class="msw-copy"><span class="msw-name">${esc(app.name)}</span><span class="msw-sub">${esc(subtitle)}</span></span>`
				+ trail
				+ "</button>";
		}).join("");

		const singleHint = !loading && loadedOnce && apps.length <= 1
			? '<p class="msw-empty" data-testid="minnex-switcher-single-hint">Other installed Minnex apps on this computer appear here.</p>'
			: "";
		const noteHtml = notice
			? `<p class="msw-note" role="status" data-testid="minnex-switcher-note">${esc(notice)}</p>`
			: "";
		const sharingLinkHtml = showSharingLink
			? '<button type="button" role="menuitem" class="msw-foot-link" data-switcher-sharing data-testid="minnex-switcher-sharing">Devices &amp; sharing</button>'
			: "";
		const footerHtml = '<div class="msw-foot" data-testid="minnex-switcher-footer">'
			+ `<span class="msw-foot-brand" data-testid="minnex-switcher-brand">${minnexMasterMarkSvg(18, 1.35)}<span class="msw-foot-wordmark">minnex</span></span>`
			+ sharingLinkHtml
			+ "</div>";

		menu.innerHTML = '<div class="msw-head">'
			+ '<span class="msw-title">Minnex apps</span>'
			+ (computerName ? `<span class="msw-host" title="${esc(computerName)}">${esc(computerName)}</span>` : "")
			+ "</div>"
			+ `<div class="msw-list">${rowsHtml}</div>`
			+ singleHint
			+ noteHtml
			+ footerHtml;
	}

	async function refresh() {
		if (typeof appsApi?.list !== "function") {
			loadedOnce = true;
			loading = false;
			renderMenu();
			return;
		}
		const seq = ++loadSeq;
		loading = true;
		renderMenu();
		try {
			const data = await appsApi.list();
			if (seq !== loadSeq) return;
			viaGateway = Boolean(data?.viaGateway);
			remoteViewer = Boolean(data?.remoteViewer);
			computerName = typeof data?.computerName === "string" ? data.computerName.trim() : "";
			const list = Array.isArray(data?.apps) && data.apps.length > 0 ? data.apps : FALLBACK_APPS;
			apps = list.map((item) => ({
				id: String(item.id ?? ""),
				name: String(item.name ?? item.id ?? ""),
				version: String(item.version ?? ""),
				running: Boolean(item.running),
				current: Boolean(item.current),
				gatewayPath: typeof item.gatewayPath === "string" ? item.gatewayPath : `/${item.id}/`,
				canOpenLocally: Boolean(item.canOpenLocally),
			}));
			loadedOnce = true;
			loading = false;
			renderMenu();
		} catch (error) {
			if (seq !== loadSeq || error?.name === "AbortError") return;
			loadedOnce = true;
			loading = false;
			renderMenu();
		}
	}

	function close({ restoreFocus = false } = {}) {
		if (!open) return;
		open = false;
		openingId = null;
		notice = "";
		renderMenu();
		if (restoreFocus && activeTrigger?.isConnected) {
			activeTrigger.focus?.({ preventScroll: true });
		}
		activeTrigger = null;
	}

	function openFrom(trigger) {
		activeTrigger = trigger ?? null;
		open = true;
		notice = "";
		renderMenu();
		const firstItem = menu.querySelector?.('[role="menuitem"]');
		firstItem?.focus?.({ preventScroll: true });
		void refresh();
	}

	async function handlePickApp(appId) {
		const app = apps.find((item) => item.id === appId);
		if (!app) return;
		if (app.current) {
			close({ restoreFocus: true });
			return;
		}
		if (viaGateway) {
			const target = safeGatewayPath(app);
			if (!target) return;
			close();
			navigate(target);
			return;
		}
		if (remoteViewer) {
			notice = `Open ${app.name} from the host computer or through Minnex Node.`;
			renderMenu();
			return;
		}
		if (!app.running || !app.canOpenLocally) {
			notice = `${app.name} is installed but not currently running.`;
			renderMenu();
			return;
		}
		if (typeof appsApi?.open !== "function") return;
		openingId = app.id;
		notice = "";
		renderMenu();
		try {
			const answer = await appsApi.open(app.id);
			if (!open) return;
			const url = answer?.url;
			if (!isSafeLoopbackHandoffUrl(url)) {
				openingId = null;
				notice = `${app.name} could not be opened right now.`;
				renderMenu();
				return;
			}
			openingId = null;
			close();
			openWindow(url);
		} catch (error) {
			if (!open) return;
			openingId = null;
			notice = error?.message || `${app.name} is not currently running.`;
			renderMenu();
			void refresh();
		}
	}

	const handledEvents = new WeakSet();

	const onTriggerClick = (event) => {
		if (!event || handledEvents.has(event)) return;
		const trigger = event.target?.closest?.("[data-minnex-switcher]");
		if (!trigger) return;
		handledEvents.add(event);
		event.stopPropagation?.();
		if (open) {
			close({ restoreFocus: true });
		} else {
			openFrom(trigger);
		}
	};

	const onPointerDown = (event) => {
		if (!open || !event || handledEvents.has(event)) return;
		handledEvents.add(event);
		if (event.target?.closest?.(".msw-menu") || event.target?.closest?.("[data-minnex-switcher]")) return;
		close();
	};

	const onDocKeyDown = (event) => {
		if (!open || !event || handledEvents.has(event)) return;
		if (event.key === "Escape") {
			handledEvents.add(event);
			event.preventDefault?.();
			close({ restoreFocus: true });
		}
	};

	const onMenuClick = (event) => {
		const sharing = event.target?.closest?.("[data-switcher-sharing]");
		if (sharing) {
			close();
			onGo("/settings?part=network");
			return;
		}
		const item = event.target?.closest?.("[data-switcher-app]");
		if (item && !item.disabled) {
			void handlePickApp(item.dataset.switcherApp);
		}
	};

	const onMenuKeyDown = (event) => {
		if (event.key === "Escape") {
			handledEvents.add(event);
			event.preventDefault?.();
			close({ restoreFocus: true });
			return;
		}
		if (event.key === "Tab") {
			close();
			return;
		}
		const items = [...(menu.querySelectorAll?.('[role="menuitem"]:not(:disabled)') ?? [])];
		if (!items.length) return;
		const idx = items.indexOf(document.activeElement);
		if (event.key === "ArrowDown") {
			event.preventDefault?.();
			items[(idx + 1 + items.length) % items.length]?.focus?.();
		} else if (event.key === "ArrowUp") {
			event.preventDefault?.();
			items[(idx - 1 + items.length) % items.length]?.focus?.();
		} else if (event.key === "Home") {
			event.preventDefault?.();
			items[0]?.focus?.();
		} else if (event.key === "End") {
			event.preventDefault?.();
			items[items.length - 1]?.focus?.();
		}
	};

	document.body.addEventListener?.("click", onTriggerClick);
	document.body.addEventListener?.("pointerdown", onPointerDown);
	document.body.addEventListener?.("keydown", onDocKeyDown);
	document.addEventListener?.("pointerdown", onPointerDown);
	document.addEventListener?.("keydown", onDocKeyDown);
	menu.addEventListener("click", onMenuClick);
	menu.addEventListener("keydown", onMenuKeyDown);

	return Object.freeze({
		menu,
		isOpen: () => open,
		open: openFrom,
		close,
		refresh,
		destroy() {
			document.body.removeEventListener?.("click", onTriggerClick);
			document.body.removeEventListener?.("pointerdown", onPointerDown);
			document.body.removeEventListener?.("keydown", onDocKeyDown);
			document.removeEventListener?.("pointerdown", onPointerDown);
			document.removeEventListener?.("keydown", onDocKeyDown);
			menu.remove();
		},
	});
}
