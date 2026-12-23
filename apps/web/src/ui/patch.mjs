// Draws markup into an element by patching what is there instead of replacing it: an element that stays keeps its node,
// so a field being typed in keeps its focus, its text, its caret and its selection, a list keeps its scroll, and a drag
// that started on a node is not cut off. Elements are matched by a key (`data-key`, else `data-id`, `data-section`,
// `data-offer`, `data-anchor`, `data-tiles` or `data-edit-host`) and otherwise by their tag in order. An element marked
// `data-keep` is matched and kept as it is, with what is inside it: a part that draws itself (a map, the editors of a
// section) lives there. A field that has the focus keeps its value whatever the markup says.

const KEYS = [
	"data-key",
	"data-id",
	"data-section",
	"data-offer",
	"data-anchor",
	"data-tiles",
	"data-edit-host",
	"data-dim",
	"data-facet",
	"data-bucket",
	"data-toggle",
	"data-card",
	"data-year",
	"data-apart",
	"data-circle",
	"data-me",
	"data-person",
	"data-style",
];
/** Attributes managed live by veil.mjs once an image is bound to its thumbnail URL. */
const VEIL_ATTRS = new Set(["src", "data-clear", "data-veiled", "data-veil-gone", "hidden", "style"]);

const isElement = (node) => typeof node?.localName === "string";
const keyOf = (node) => {
	if (!isElement(node)) return null;
	for (const name of KEYS) {
		const value = node.getAttribute(name);
		if (value !== null) return `${node.localName}|${name}=${value}`;
	}
	return null;
};
const attributeNames = (element) => (typeof element.getAttributeNames === "function" ? element.getAttributeNames() : [...element.attributes.keys()]);
const focused = () => globalThis.document?.activeElement ?? null;
const isField = (element) => element.localName === "input" || element.localName === "textarea" || element.localName === "select";

/**
 * Makes the children of `target` what `html` says, changing only what differs.
 * @param {HTMLElement} target
 * @param {string} html
 */
export function patchHtml(target, html) {
	if (typeof globalThis.document?.createElement !== "function" || typeof target?.localName !== "string" || typeof target.insertBefore !== "function" || !target.childNodes || typeof target.childNodes[Symbol.iterator] !== "function") {
		if (target) target.innerHTML = html;
		return target;
	}
	const fresh = globalThis.document.createElement(target.localName === "tbody" ? "tbody" : "div");
	fresh.innerHTML = html;
	patchChildren(target, fresh);
	return target;
}

/** Makes the children of `target` those of `source`, moving the nodes of `source` in where nothing matches. */
export function patchChildren(target, source) {
	const old = [...target.childNodes];
	const keyed = new Map();
	for (const node of old) {
		const key = keyOf(node);
		if (key !== null && !keyed.has(key)) keyed.set(key, node);
	}
	const used = new Set();
	let cursor = 0;
	const next = [...source.childNodes];
	for (let at = 0; at < next.length; at++) {
		const wanted = next[at];
		const key = keyOf(wanted);
		let match = null;
		if (key !== null) {
			const candidate = keyed.get(key);
			if (candidate && !used.has(candidate)) match = candidate;
		} else {
			for (let look = cursor; look < old.length; look++) {
				const candidate = old[look];
				if (used.has(candidate) || keyOf(candidate) !== null) continue;
				if (isElement(candidate) ? isElement(wanted) && candidate.localName === wanted.localName : !isElement(wanted)) {
					match = candidate;
					cursor = look + 1;
					break;
				}
			}
		}
		let node;
		if (match) {
			used.add(match);
			patchNode(match, wanted);
			node = match;
		} else {
			node = wanted;
		}
		const here = target.childNodes[at];
		if (here !== node) target.insertBefore(node, here ?? null);
	}
	for (const node of old) if (!used.has(node) && node.parentNode === target) target.removeChild(node);
}

function patchNode(target, source) {
	if (!isElement(target)) {
		if (target.data !== source.data) target.data = source.data;
		return;
	}
	const kept = target.hasAttribute("data-keep") && !isField(target);
	const holdsFocus = focused() === target;
	const veilSrc = target.localName === "img" ? source.getAttribute("data-veil-src") : null;
	const keepVeiledImg = Boolean(veilSrc && (target.getAttribute("src") === veilSrc || target.getAttribute("data-veil-src") === veilSrc));
	for (const name of attributeNames(target)) {
		if (!source.hasAttribute(name) && !(holdsFocus && name === "value") && !(keepVeiledImg && VEIL_ATTRS.has(name))) target.removeAttribute(name);
	}
	for (const name of attributeNames(source)) {
		if (holdsFocus && name === "value") continue;
		if (keepVeiledImg && (name === "data-veil-src" || VEIL_ATTRS.has(name))) continue;
		const value = source.getAttribute(name);
		if (target.getAttribute(name) !== value) target.setAttribute(name, value);
	}
	if (kept) return;
	if (isField(target)) {
		// A field being typed in keeps what is typed; another one shows what the markup says.
		if (holdsFocus) return;
		if (target.localName === "textarea") {
			const text = source.textContent;
			if (target.value !== text) target.value = text;
			return;
		}
		if (target.localName === "input") {
			const value = source.getAttribute("value") ?? "";
			if (target.value !== value) target.value = value;
			return;
		}
	}
	patchChildren(target, source);
	if (target.localName === "select" && !holdsFocus) {
		const chosen = [...source.querySelectorAll("option")].findIndex((option) => option.hasAttribute("selected"));
		if (chosen >= 0 && "selectedIndex" in target) target.selectedIndex = chosen;
	}
}
