// Settings -> Albums: library-wide toggle for automatic album creation from exported libraries
// (Apple Photos osxphotos, Google Takeout, and Minnex XMP sidecars) plus safe, undoable removal
// of unmodified auto-imported albums.
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";

export const IMPORT_ALBUMS_SETTING = "albums.importFromSources";
export const IMPORT_FAVORITES_SETTING = "favorites.importFromSources";

/**
 * Extracts `{ removable, modified }` counts from `GET /api/app/albums`.
 * @param {object | null | undefined} answer
 */
export function importedAlbumCountsOf(answer) {
	if (!answer || typeof answer !== "object") {
		return { removable: 0, modified: 0 };
	}
	if (
		typeof answer.importedRemovableCount === "number" &&
		typeof answer.importedModifiedCount === "number"
	) {
		return {
			removable: Math.max(0, answer.importedRemovableCount),
			modified: Math.max(0, answer.importedModifiedCount),
		};
	}
	const albums = Array.isArray(answer.albums) ? answer.albums : [];
	let removable = 0;
	let modified = 0;
	for (const album of albums) {
		if (!album?.source) continue;
		if (album.removable === false) modified += 1;
		else removable += 1;
	}
	return { removable, modified };
}

/**
 * Renders the Settings -> Albums & favorites section body.
 * @param {{ enabled: boolean, favoritesEnabled?: boolean, counts: { removable: number, modified: number } | null, busy: boolean }} options
 */
export function renderAlbumsSection({ enabled, favoritesEnabled = false, counts, busy }) {
	const switchHtml = [
		`<button type="button" role="switch" class="st-toggle${enabled ? " on" : ""}" data-importalbums data-testid="settings-import-albums" aria-checked="${enabled}"${busy ? " disabled" : ""}>`,
		'<span class="st-knob" aria-hidden="true"></span>',
		"<span><b>Import albums from exported libraries</b>",
		"<small>Creates albums from Apple Photos (osxphotos), Google Takeout, and XMP sidecars. Off by default. You can turn this on or off anytime without re-importing.</small>",
		"</span></button>",
		`<button type="button" role="switch" class="st-toggle${favoritesEnabled ? " on" : ""}" data-importfavorites data-testid="settings-import-favorites" aria-checked="${favoritesEnabled}"${busy ? " disabled" : ""}>`,
		'<span class="st-knob" aria-hidden="true"></span>',
		"<span><b>Import favorites from exported libraries</b>",
		"<small>Marks favorites from Apple Photos (osxphotos). Off by default. You can turn this on or off anytime in Settings without re-importing.</small>",
		"</span></button>",
	].join("");

	if (!counts) {
		return `${switchHtml}<div class="st-sens-bar" data-testid="settings-imported-albums-summary"><p class="st-sens-copy">Checking imported albums…</p></div>`;
	}

	if (counts.error) {
		return [
			switchHtml,
			'<div class="st-sens-bar" data-testid="settings-imported-albums-summary">',
			'<div class="st-sens-copy"><b data-testid="settings-imported-albums-count">Imported album count could not be read right now.</b><span>All photos and any albums you created stay untouched.</span></div>',
			'<button type="button" class="btn" data-remove-imported-albums data-testid="settings-remove-imported-albums" disabled>Remove imported albums…</button>',
			"</div>",
		].join("");
	}

	const { removable, modified } = counts;
	let headline;
	let detail;
	if (removable > 0) {
		headline = `${fmt(removable)} auto-imported ${removable === 1 ? "album" : "albums"} in your library.`;
		detail =
			modified > 0
				? `${fmt(modified)} imported ${modified === 1 ? "album" : "albums"} you edited, your own albums, and all photos will be kept.`
				: "Removing them keeps all photos and any albums you created or edited.";
	} else if (modified > 0) {
		headline = "No unmodified imported albums to remove.";
		detail = `${fmt(modified)} imported ${modified === 1 ? "album" : "albums"} you edited ${modified === 1 ? "is" : "are"} kept alongside your own albums.`;
	} else {
		headline = "No auto-imported albums in your library.";
		detail = "All photos and any albums you created stay untouched.";
	}

	const summaryBar = [
		'<div class="st-sens-bar" data-testid="settings-imported-albums-summary">',
		`<div class="st-sens-copy"><b data-testid="settings-imported-albums-count">${esc(headline)}</b><span>${esc(detail)}</span></div>`,
		`<button type="button" class="btn" data-remove-imported-albums data-testid="settings-remove-imported-albums"${removable === 0 || busy ? " disabled" : ""}>${busy ? "Working…" : "Remove imported albums…"}</button>`,
		"</div>",
	].join("");

	return `${switchHtml}${summaryBar}`;
}

/**
 * Opens the narrow confirmation modal for removing unmodified auto-imported albums.
 * @param {{ removable: number, modified: number, onConfirm: () => Promise<void> }} options
 */
export function openRemoveImportedAlbumsModal({
	removable,
	modified,
	onConfirm,
}) {
	let working = false;
	const modal = openModal({
		title: "Remove imported albums?",
		size: "narrow",
		className: "st-confirm",
		mayClose: () => !working,
	});
	const noun = `${fmt(removable)} auto-imported ${removable === 1 ? "album" : "albums"}`;
	const keptLine =
		modified > 0
			? `All photos in your library, your own albums, and ${fmt(modified)} imported ${modified === 1 ? "album" : "albums"} you edited are kept.`
			: "All photos in your library and any albums you created or edited are kept.";
	modal.body.innerHTML = [
		`<p class="st-modal-text">This removes ${esc(noun)} created from Apple Photos, Google Takeout, or XMP sidecars.</p>`,
		`<p class="st-modal-text">${esc(keptLine)} You can undo this right away or turn imported albums back on anytime without re-importing.</p>`,
		'<p class="st-modal-err" role="alert" data-modal-err hidden></p>',
	].join("");
	modal.foot.innerHTML = [
		'<button type="button" class="btn" data-modal-close>Cancel</button>',
		'<button type="button" class="btn primary" data-confirm-remove-imported-albums data-testid="settings-confirm-remove-imported-albums">Remove imported albums</button>',
	].join("");

	const errEl = modal.body.querySelector("[data-modal-err]");
	const confirmBtn = modal.foot.querySelector(
		"[data-confirm-remove-imported-albums]",
	);
	const cancelBtn = modal.foot.querySelector("[data-modal-close]");

	confirmBtn.addEventListener("click", async () => {
		if (working) return;
		working = true;
		confirmBtn.disabled = true;
		cancelBtn.disabled = true;
		confirmBtn.textContent = "Removing…";
		errEl.hidden = true;
		errEl.textContent = "";
		try {
			await onConfirm();
			working = false;
			modal.close();
		} catch (error) {
			working = false;
			confirmBtn.disabled = false;
			cancelBtn.disabled = false;
			confirmBtn.textContent = "Remove imported albums";
			errEl.textContent =
				error?.message ?? "Imported albums could not be removed.";
			errEl.hidden = false;
		}
	});
	return modal;
}
