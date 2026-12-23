// Redrawing a form must not take the cursor from the field being typed in: the field that had focus (marked with
// data-focus) is found again after the redraw and gets it back, with its text selection.

/**
 * @param {HTMLElement} root
 * @param {() => void} draw  replaces the content of `root`
 */
export function keepFocus(root, draw) {
	const active = document.activeElement instanceof HTMLElement && root.contains(document.activeElement) ? document.activeElement : null;
	const key = active?.dataset.focus ?? null;
	const from = active?.selectionStart ?? null;
	const to = active?.selectionEnd ?? null;
	draw();
	if (!key) return;
	const again = root.querySelector(`[data-focus="${CSS.escape(key)}"]`);
	if (!again) return;
	again.focus({ preventScroll: true });
	if (from !== null && typeof again.setSelectionRange === "function") {
		try {
			again.setSelectionRange(from, to);
		} catch {
			// Not every kind of field has a text selection.
		}
	}
}
