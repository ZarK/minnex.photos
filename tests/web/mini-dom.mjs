// A small document for tests of parts that draw HTML and then work with what they drew: elements parsed from markup,
// attributes, classes, data and boolean properties, simple selectors (tag, .class, [attr], [attr="value"], :not(),
// :disabled, :scope, descendants, children, lists), moving and copying elements (an element in the document takes the
// focus, and a focused one that moves or goes lets go of it, as on a page), events that bubble, and whether an element
// is in the document.

const VOID = new Set(["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"]);
const ENTITIES = { amp: "&", lt: "<", gt: ">", quot: '"', apos: "'", nbsp: "\u00a0", "#39": "'", "#x27": "'" };
const decode = (text) => text.replace(/&(#x?[0-9a-f]+|[a-z]+);/gi, (whole, name) => ENTITIES[name.toLowerCase()] ?? (name.startsWith("#x") ? String.fromCodePoint(Number.parseInt(name.slice(2), 16)) : name.startsWith("#") ? String.fromCodePoint(Number(name.slice(1))) : whole));
const escapeText = (text) => text.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
const escapeAttribute = (text) => text.replace(/&/g, "&amp;").replace(/"/g, "&quot;");
const camel = (name) => name.replace(/-([a-z])/g, (_, letter) => letter.toUpperCase());
const dashed = (key) => key.replace(/[A-Z]/g, (letter) => `-${letter.toLowerCase()}`);

class Text {
	constructor(data) {
		this.data = data;
		this.parentNode = null;
	}

	get textContent() { return this.data; }
}

/** Parses markup into nodes. */
function parse(html) {
	const root = [];
	const open = [];
	const add = (node) => {
		const parent = open.at(-1);
		if (parent) {
			node.parentNode = parent;
			parent.childNodes.push(node);
		} else root.push(node);
	};
	const token = /<!--[\s\S]*?-->|<\/([a-zA-Z0-9-]+)\s*>|<([a-zA-Z0-9-]+)((?:\s+[^\s"'>/=]+(?:\s*=\s*(?:"[^"]*"|'[^']*'|[^\s>]+))?)*)\s*(\/?)>|([^<]+)/g;
	for (const match of html.matchAll(token)) {
		const [, closing, tag, attributes, selfClosing, text] = match;
		if (text !== undefined) add(new Text(decode(text)));
		else if (closing) {
			const at = open.findLastIndex((element) => element.localName === closing.toLowerCase());
			if (at >= 0) open.length = at;
		} else if (tag) {
			const element = new Element(tag);
			for (const [, name, , double, single, bare] of (attributes ?? "").matchAll(/([^\s"'>/=]+)(\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+)))?/g)) {
				element.attributes.set(name.toLowerCase(), decode(double ?? single ?? bare ?? ""));
			}
			add(element);
			if (!VOID.has(element.localName) && !selfClosing) open.push(element);
		}
	}
	return root;
}

/** Splits a selector list at its top-level commas. */
function splitList(selector) {
	const parts = [];
	let depth = 0;
	let from = 0;
	for (let at = 0; at < selector.length; at++) {
		const char = selector[at];
		if (char === "(" || char === "[") depth++;
		else if (char === ")" || char === "]") depth--;
		else if (char === "," && depth === 0) {
			parts.push(selector.slice(from, at).trim());
			from = at + 1;
		}
	}
	parts.push(selector.slice(from).trim());
	return parts;
}

/** One compound selector as tests: tag, classes, attributes, :not(), :disabled and :scope (the element asked). */
function compound(text) {
	const tests = [];
	const part = /^([a-zA-Z][a-zA-Z0-9-]*|\*)|\.([a-zA-Z0-9_-]+)|\[([^\]=\s]+)(?:=(?:"([^"]*)"|'([^']*)'|([^\]]*)))?\]|:not\(([^()]*(?:\([^()]*\))?[^()]*)\)|:disabled|:scope/g;
	for (const match of text.matchAll(part)) {
		const [whole, tag, className, attribute, double, single, bare, not] = match;
		if (tag && tag !== "*") tests.push((element) => element.localName === tag.toLowerCase());
		else if (className) tests.push((element) => element.classList.contains(className));
		else if (attribute) {
			const value = double ?? single ?? bare;
			tests.push((element) => element.attributes.has(attribute) && (value === undefined || element.attributes.get(attribute) === value));
		} else if (not !== undefined) {
			const inner = compound(not);
			tests.push((element, scope) => !inner(element, scope));
		} else if (whole === ":disabled") tests.push((element) => element.attributes.has("disabled"));
		else if (whole === ":scope") tests.push((element, scope) => element === scope);
	}
	return (element, scope) => tests.every((check) => check(element, scope));
}

/**
 * A complex selector as its compounds from left to right, each saying whether the next one must be its child (`>`)
 * rather than any element inside it.
 */
function chainOf(complex) {
	const chain = [];
	for (const part of complex.replace(/\s*>\s*/g, " > ").split(/\s+(?![^[(]*[\])])/).filter(Boolean)) {
		if (part === ">") chain.at(-1).child = true;
		else chain.push({ test: compound(part), child: false });
	}
	return chain;
}

/** `scope`: the element a query starts from, which `:scope` names. */
function matcher(selector, scope = null) {
	const lists = splitList(selector).map(chainOf);
	const from = (chain, at, element) => {
		if (!chain[at].test(element, scope)) return false;
		if (at === 0) return true;
		if (chain[at - 1].child) return element.parentElement !== null && from(chain, at - 1, element.parentElement);
		for (let node = element.parentElement; node; node = node.parentElement) if (from(chain, at - 1, node)) return true;
		return false;
	};
	return (element) => lists.some((chain) => from(chain, chain.length - 1, element));
}

/**
 * Takes a node out of where it is, to move it or to drop it. As on a page, a focused element that goes out of the
 * document with it, or only moves, lets go of the focus: it goes to the body.
 */
function unlink(node) {
	const parent = node.parentNode;
	if (!parent) return;
	const focused = globalThis.document?.activeElement;
	const lets = node instanceof Element && node.isConnected && focused && node.contains(focused);
	parent.childNodes.splice(parent.childNodes.indexOf(node), 1);
	node.parentNode = null;
	if (lets) globalThis.document.activeElement = globalThis.document.body;
}

export class Element {
	constructor(tag) {
		this.localName = tag.toLowerCase();
		this.attributes = new Map();
		this.childNodes = [];
		this.parentNode = null;
		this.listeners = new Map();
		const element = this;
		const properties = new Map();
		this.style = {
			setProperty(name, value) { properties.set(name, String(value)); },
			removeProperty(name) { properties.delete(name); },
			getPropertyValue(name) {
				if (properties.has(name)) return properties.get(name);
				const inline = element.attributes.get("style") ?? "";
				for (const entry of inline.split(";")) {
					const at = entry.indexOf(":");
					if (at > 0 && entry.slice(0, at).trim() === name) return entry.slice(at + 1).trim();
				}
				return "";
			},
		};
		this.clientWidth = 720;
		this.clientHeight = 0;
		this.dataset = new Proxy({}, {
			get: (_, key) => element.attributes.get(`data-${dashed(String(key))}`),
			set: (_, key, value) => { element.attributes.set(`data-${dashed(String(key))}`, String(value)); return true; },
			deleteProperty: (_, key) => { element.attributes.delete(`data-${dashed(String(key))}`); return true; },
			has: (_, key) => element.attributes.has(`data-${dashed(String(key))}`),
			ownKeys: () => [...element.attributes.keys()].filter((name) => name.startsWith("data-")).map((name) => camel(name.slice(5))),
			getOwnPropertyDescriptor: (_, key) => (element.attributes.has(`data-${dashed(String(key))}`) ? { enumerable: true, configurable: true, value: element.attributes.get(`data-${dashed(String(key))}`) } : undefined),
		});
		this.classList = {
			contains: (name) => (element.attributes.get("class") ?? "").split(/\s+/).includes(name),
			add: (...names) => {
				for (const name of names) element.classList.toggle(name, true);
			},
			remove: (...names) => {
				for (const name of names) element.classList.toggle(name, false);
			},
			replace: (from, to) => {
				if (!element.classList.contains(from)) return false;
				const list = (element.attributes.get("class") ?? "").split(/\s+/).filter(Boolean);
				element.attributes.set("class", [...new Set(list.map((name) => (name === from ? to : name)))].join(" "));
				return true;
			},
			toggle(name, force) {
				const list = (element.attributes.get("class") ?? "").split(/\s+/).filter(Boolean);
				const on = force ?? !list.includes(name);
				const next = on ? (list.includes(name) ? list : [...list, name]) : list.filter((entry) => entry !== name);
				element.attributes.set("class", next.join(" "));
				return on;
			},
		};
	}

	get tagName() { return this.localName.toUpperCase(); }
	get className() { return this.attributes.get("class") ?? ""; }
	set className(value) { this.attributes.set("class", value); }
	get id() { return this.attributes.get("id") ?? ""; }
	get name() { return this.attributes.get("name") ?? ""; }
	set name(value) { this.attributes.set("name", String(value)); }
	get type() { return this.attributes.get("type") ?? (this.localName === "button" ? "submit" : ""); }
	set type(value) { this.attributes.set("type", String(value)); }
	get elements() {
		if (this.localName !== "form") return undefined;
		const controls = this.querySelectorAll("input, select, textarea, button, fieldset");
		for (const control of controls) {
			const name = control.name;
			if (name && !(name in controls)) controls[name] = control;
		}
		return controls;
	}
	get hidden() { return this.attributes.has("hidden"); }
	set hidden(value) { this.toggleAttribute("hidden", Boolean(value)); }
	get disabled() { return this.attributes.has("disabled"); }
	set disabled(value) { this.toggleAttribute("disabled", Boolean(value)); }
	get value() { return this.typed ?? this.attributes.get("value") ?? ""; }
	set value(text) { this.typed = String(text); }
	// A checkbox's state starts from its checked attribute and is its own once set or clicked.
	get checked() { return this.ticked ?? this.attributes.has("checked"); }
	set checked(on) { this.ticked = Boolean(on); }
	get parentElement() { return this.parentNode instanceof Element ? this.parentNode : null; }
	get children() { return this.childNodes.filter((node) => node instanceof Element); }
	get firstElementChild() { return this.children[0] ?? null; }
	get nextElementSibling() {
		const siblings = this.parentNode?.children ?? [];
		return siblings[siblings.indexOf(this) + 1] ?? null;
	}
	get previousElementSibling() {
		const siblings = this.parentNode?.children ?? [];
		return siblings[siblings.indexOf(this) - 1] ?? null;
	}
	get isConnected() {
		let node = this;
		while (node.parentNode) node = node.parentNode;
		return node.connected === true;
	}

	getAttribute(name) { return this.attributes.get(name) ?? null; }
	getAttributeNames() { return [...this.attributes.keys()]; }
	setAttribute(name, value) { this.attributes.set(name, String(value)); }
	removeAttribute(name) { this.attributes.delete(name); }
	hasAttribute(name) { return this.attributes.has(name); }
	toggleAttribute(name, on) {
		if (on) this.attributes.set(name, "");
		else this.attributes.delete(name);
	}

	get textContent() { return this.childNodes.map((node) => node.textContent).join(""); }
	set textContent(value) { this.replaceChildren(...(value ? [new Text(String(value))] : [])); }

	get innerHTML() { return this.childNodes.map(serialize).join(""); }
	set innerHTML(html) { this.replaceChildren(...parse(String(html))); }
	get outerHTML() { return serialize(this); }
	set outerHTML(html) { this.replaceWith(...parse(String(html))); }

	replaceChildren(...nodes) {
		for (const node of [...this.childNodes]) unlink(node);
		this.append(...nodes);
	}

	append(...nodes) {
		for (const node of nodes) {
			unlink(node);
			node.parentNode = this;
			this.childNodes.push(node);
		}
	}

	prepend(...nodes) {
		for (const node of nodes) unlink(node);
		this.childNodes.unshift(...nodes);
		for (const node of nodes) node.parentNode = this;
	}

	insertBefore(node, reference) {
		if (!reference) {
			this.append(node);
			return node;
		}
		unlink(node);
		node.parentNode = this;
		this.childNodes.splice(this.childNodes.indexOf(reference), 0, node);
		return node;
	}

	insertAdjacentHTML(position, html) {
		const nodes = parse(String(html));
		const parent = this.parentNode;
		const place = (list, at) => {
			for (const node of nodes) node.parentNode = list === this.childNodes ? this : parent;
			list.splice(at, 0, ...nodes);
		};
		if (position === "beforeend") place(this.childNodes, this.childNodes.length);
		else if (position === "afterbegin") place(this.childNodes, 0);
		else if (position === "beforebegin") place(parent.childNodes, parent.childNodes.indexOf(this));
		else if (position === "afterend") place(parent.childNodes, parent.childNodes.indexOf(this) + 1);
	}

	after(...nodes) {
		const parent = this.parentNode;
		if (!parent) return;
		for (const node of nodes) unlink(node);
		parent.childNodes.splice(parent.childNodes.indexOf(this) + 1, 0, ...nodes);
		for (const node of nodes) node.parentNode = parent;
	}

	contains(node) {
		for (let at = node; at; at = at.parentNode) if (at === this) return true;
		return false;
	}

	cloneNode(deep = false) {
		const copy = new Element(this.localName);
		for (const [name, value] of this.attributes) copy.attributes.set(name, value);
		if (deep) copy.append(...parse(this.innerHTML));
		return copy;
	}

	remove() {
		unlink(this);
	}

	removeChild(node) {
		if (node.parentNode === this) unlink(node);
		return node;
	}

	replaceWith(...nodes) {
		const parent = this.parentNode;
		if (!parent) return;
		for (const node of nodes) if (node !== this) unlink(node);
		const at = parent.childNodes.indexOf(this);
		unlink(this);
		parent.childNodes.splice(at, 0, ...nodes);
		for (const node of nodes) node.parentNode = parent;
	}

	matches(selector) { return matcher(selector)(this); }

	closest(selector) {
		const test = matcher(selector);
		for (let node = this; node; node = node.parentElement) if (test(node)) return node;
		return null;
	}

	querySelectorAll(selector) {
		const test = matcher(selector, this);
		const found = [];
		const walk = (element) => {
			for (const child of element.children) {
				if (test(child)) found.push(child);
				walk(child);
			}
		};
		walk(this);
		return found;
	}

	querySelector(selector) { return this.querySelectorAll(selector)[0] ?? null; }

	addEventListener(type, listener, options) {
		const set = this.listeners.get(type) ?? new Set();
		set.add(listener);
		this.listeners.set(type, set);
		options?.signal?.addEventListener("abort", () => set.delete(listener));
	}

	removeEventListener(type, listener) { this.listeners.get(type)?.delete(listener); }
	/** Takes the focus, as on a page: only an element in the document can have it. */
	focus() {
		if (this.isConnected) globalThis.document.activeElement = this;
	}
	/** Selects the text of a field; the test document keeps no selection. */
	select() {}
	getBoundingClientRect() { return { top: 0, left: 0, right: 0, bottom: 0, width: 0, height: 0 }; }
}

function serialize(node) {
	if (node instanceof Text) return escapeText(node.data);
	const attributes = [...node.attributes].map(([name, value]) => (value === "" && (name === "hidden" || name === "disabled") ? ` ${name}` : ` ${name}="${escapeAttribute(value)}"`)).join("");
	return VOID.has(node.localName) ? `<${node.localName}${attributes}>` : `<${node.localName}${attributes}>${node.childNodes.map(serialize).join("")}</${node.localName}>`;
}

/**
 * A click on `element` as a page would get it: it goes to the listeners of the element and of every element above
 * it. Answers the promises the listeners returned, to wait for. A click of a mouse or a finger counts its presses in
 * `detail`; one that Enter or Space made on a button has 0.
 */
export function click(element, { shiftKey = false, detail = 1 } = {}) {
	const event = { type: "click", target: element, shiftKey, detail, button: 0, metaKey: false, ctrlKey: false, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; } };
	// A click on a checkbox turns it before the listeners hear it, as in a browser.
	if (element.localName === "input" && element.getAttribute("type") === "checkbox") element.checked = !element.checked;
	const waits = [];
	for (let node = element; node; node = node.parentElement) {
		for (const listener of node.listeners.get("click") ?? []) waits.push(listener(event));
	}
	return Promise.all(waits);
}

/** Enter or Space on a button: the button has the focus, and the click the keys make has no pointer presses. */
export function pressWithKeys(button) {
	button.focus();
	return click(button, { detail: 0 });
}

/** A mouse or a finger on a button, as Edge and Chrome take it: the press gives the button the focus, then clicks it. */
export function pressWithPointer(button) {
	button.focus();
	return click(button);
}

/** Makes this the test's document: a body in the document, and the few globals the parts read. */
export function installDocument() {
	const body = new Element("body");
	body.connected = true;
	const html = new Element("html");
	globalThis.document = {
		body,
		activeElement: body,
		documentElement: html,
		scrollingElement: body,
		createElement: (tag) => new Element(tag),
		addEventListener() {},
		removeEventListener() {},
		querySelector: (selector) => body.querySelector(selector),
		querySelectorAll: (selector) => body.querySelectorAll(selector),
	};
	globalThis.window ??= { addEventListener() {}, removeEventListener() {} };
	globalThis.getComputedStyle = () => ({ fontSize: "16px", gridTemplateColumns: "", rowGap: "0" });
	globalThis.ResizeObserver = class { observe() {} disconnect() {} unobserve() {} };
	globalThis.HTMLElement = Element;
	globalThis.CSS ??= { escape: (value) => String(value).replace(/["\\]/g, "\\$&") };
	return body;
}

/**
 * Lays grids out as a page of some width does: an element with one of the classes of `columns` has that many columns,
 * as getComputedStyle answers them, and any other element none. Answers a function that lays them out again with
 * other numbers and tells every ResizeObserver, as a page that got wider or narrower does.
 * @param {Record<string, number>} columns  columns by class
 */
export function layOutGrids(columns) {
	let current = columns;
	const watching = new Set();
	globalThis.getComputedStyle = (element) => {
		const count = Object.entries(current).find(([name]) => element.classList?.contains(name))?.[1] ?? 0;
		return { fontSize: "16px", gridTemplateColumns: Array.from({ length: count }, () => "160px").join(" "), rowGap: "0" };
	};
	globalThis.ResizeObserver = class {
		constructor(callback) { this.callback = callback; }
		observe() { watching.add(this); }
		unobserve() {}
		disconnect() { watching.delete(this); }
	};
	return (next) => {
		current = next;
		for (const observer of [...watching]) observer.callback([]);
	};
}
