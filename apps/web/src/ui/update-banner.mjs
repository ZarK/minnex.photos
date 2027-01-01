// Calm top-level update notice banner for recommended, security, migration, and manual updates.
// Never renders on Stage 0 builds or for silent background updates.
import { esc } from "./format.mjs";

const VISIBLE_CATEGORIES = new Set(["recommended", "security", "migration", "manual"]);

export function formatUpdateBannerSpec(updates) {
	if (!updates || updates.stage === 0) return null;
	const category = updates.category ?? null;
	if (!category || !VISIBLE_CATEGORIES.has(category)) return null;
	const version = typeof updates.availableVersion === "string" ? updates.availableVersion.trim() : "";
	if (!version) return null;

	let text = `Minnex Photos ${version} is available.`;
	if (category === "security") {
		text = `Security update Minnex Photos ${version} is available.`;
	} else if (category === "migration") {
		text = `Minnex Photos ${version} is available. Your library will be backed up before updating.`;
	} else if (category === "manual") {
		text = `Minnex Photos ${version} is available as a manual update.`;
	}
	return {
		category,
		version,
		text,
		actionLabel: category === "migration" ? "Review update" : "Open Updates",
	};
}

export function mountUpdateBanner({
	engine,
	go,
	root = globalThis.document?.body ?? null,
} = {}) {
	if (!root || typeof globalThis.document?.createElement !== "function") {
		return Object.freeze({ el: null, refresh: async () => {}, destroy() {} });
	}
	const el = document.createElement("div");
	el.className = "app-upd-banner";
	el.hidden = true;
	el.dataset.testid = "app-update-banner";
	root.append(el);

	let dismissedVersion = null;
	let destroyed = false;

	function render(updates) {
		if (destroyed) return;
		const spec = formatUpdateBannerSpec(updates);
		if (!spec || dismissedVersion === spec.version) {
			el.hidden = true;
			el.innerHTML = "";
			return;
		}
		el.hidden = false;
		el.dataset.category = spec.category;
		el.setAttribute("role", spec.category === "security" ? "alert" : "status");
		el.innerHTML = `<span>${esc(spec.text)}</span>`
			+ `<button type="button" class="app-upd-action" data-upd-open data-testid="app-update-open">${esc(spec.actionLabel)}</button>`
			+ `<button type="button" class="app-upd-dismiss" data-upd-dismiss="${esc(spec.version)}" data-testid="app-update-dismiss" aria-label="Dismiss update notice">Dismiss</button>`;
	}

	const onClick = (event) => {
		const dismissBtn = event.target?.closest?.("[data-upd-dismiss]");
		if (dismissBtn) {
			dismissedVersion = dismissBtn.dataset.updDismiss || "dismissed";
			el.hidden = true;
			return;
		}
		if (event.target?.closest?.("[data-upd-open]")) {
			go?.("/settings?part=about");
		}
	};
	el.addEventListener("click", onClick);

	async function refresh() {
		if (destroyed) return;
		try {
			let updates = null;
			if (typeof globalThis.window?.minnexDesktop?.getUpdateStatus === "function") {
				updates = await globalThis.window.minnexDesktop.getUpdateStatus();
			} else if (typeof engine?.about === "function") {
				const about = await engine.about();
				updates = about?.updates ?? null;
			}
			render(updates);
		} catch {
			// Update banner errors never disturb the main library view.
		}
	}

	return Object.freeze({
		el,
		render,
		refresh,
		destroy() {
			destroyed = true;
			el.removeEventListener("click", onClick);
			el.remove();
		},
	});
}
