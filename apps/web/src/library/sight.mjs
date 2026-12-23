// Whether the Library is in sight: its section in front, no photo open over it, and the page itself showing.
// Out of sight it does not follow the engine's changes; it catches up once when it comes back.

/**
 * @param {(shown: boolean) => void} onChange  called when the Library comes into sight or goes out of it
 */
export function createSight(onChange) {
	const parts = { area: true, photo: false, page: true };
	let shown = true;

	return Object.freeze({
		/** Sets one of `area` (the Library's section is in front), `photo` (a photo is open) and `page` (the page is showing). */
		set(part, value) {
			parts[part] = value;
			const next = parts.area && !parts.photo && parts.page;
			if (next === shown) return;
			shown = next;
			onChange(shown);
		},
		get shown() {
			return shown;
		},
	});
}
