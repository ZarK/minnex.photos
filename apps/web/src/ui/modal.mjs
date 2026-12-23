// One kind of sheet for everything that opens over a page (AM20 Part 6): large and centred on a screen, a
// full sheet on a phone. It opens only when asked, closes with Esc, its close button or a click outside,
// keeps the keyboard inside while it is open, and gives the focus back to what opened it. The page under
// it does not scroll; the sheet's own body does.
import { esc } from "./format.mjs";

const FOCUSABLE = 'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';
const open = [];

/**
 * @param {object} options
 * @param {string} options.title
 * @param {string} [options.sub]          a line beside the title
 * @param {string} [options.className]    the module's own class on the sheet, for its styles
 * @param {"wide" | "narrow"} [options.size]
 * @param {() => void} [options.onClose]  after it closed, however it closed
 * @param {() => boolean} [options.mayClose]  false keeps it open (unsaved typing)
 * @returns {{ el: HTMLElement, body: HTMLElement, foot: HTMLElement, setTitle: (title: string, sub?: string) => void, close: () => void }}
 */
export function openModal({ title, sub = "", className = "", size = "wide", onClose, mayClose }) {
	const opener = document.activeElement;
	const el = document.createElement("div");
	el.className = `app-modal ${size} ${className}`.trim();
	el.innerHTML = '<div class="app-modal-box" role="dialog" aria-modal="true" tabindex="-1">'
		+ '<header class="app-modal-head"><div class="app-modal-title"><b></b><span></span></div><button type="button" class="app-modal-x" data-modal-close aria-label="Close">×</button></header>'
		+ '<div class="app-modal-body"></div><footer class="app-modal-foot"></footer></div>';
	const box = el.querySelector(".app-modal-box");
	const setTitle = (nextTitle, nextSub = "") => {
		el.querySelector(".app-modal-title b").innerHTML = esc(nextTitle);
		el.querySelector(".app-modal-title span").innerHTML = esc(nextSub);
		box.setAttribute("aria-label", nextTitle);
	};
	setTitle(title, sub);
	document.body.append(el);
	document.body.classList.add("app-modal-open");

	let closed = false;
	function close() {
		if (closed || (mayClose && !mayClose())) return;
		closed = true;
		open.splice(open.indexOf(entry), 1);
		el.remove();
		if (open.length === 0) document.body.classList.remove("app-modal-open");
		if (opener instanceof HTMLElement && opener.isConnected) opener.focus({ preventScroll: true });
		onClose?.();
	}
	const entry = { el, close };
	open.push(entry);

	// A click outside the sheet closes it only when it also began outside: selecting text in a field and letting go
	// past the sheet's edge is no click outside.
	let pressedOutside = false;
	el.addEventListener("pointerdown", (e) => {
		pressedOutside = e.target === el;
	});
	el.addEventListener("click", (e) => {
		if ((e.target === el && pressedOutside) || e.target.closest("[data-modal-close]")) close();
	});
	el.addEventListener("keydown", (e) => {
		if (e.key !== "Tab") return;
		const items = [...box.querySelectorAll(FOCUSABLE)].filter((item) => item.offsetParent !== null);
		if (items.length === 0) return;
		const first = items[0];
		const last = items.at(-1);
		if (e.shiftKey && (document.activeElement === first || document.activeElement === box)) {
			e.preventDefault();
			last.focus();
		} else if (!e.shiftKey && document.activeElement === last) {
			e.preventDefault();
			first.focus();
		}
	});
	box.focus({ preventScroll: true });

	return { el, body: el.querySelector(".app-modal-body"), foot: el.querySelector(".app-modal-foot"), setTitle, close };
}

/** Whether a sheet is open: pages leave their own keys alone while one is. */
export const modalOpen = () => open.length > 0;

// Esc closes the sheet on top before anything under it.
document.addEventListener("keydown", (e) => {
	if (e.key !== "Escape" || open.length === 0) return;
	e.stopImmediatePropagation();
	e.preventDefault();
	open.at(-1).close();
}, true);
