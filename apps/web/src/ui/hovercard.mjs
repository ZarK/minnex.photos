// One quick hover card for everything that points at photos or needs a hint.
// `resolve(el)` returns, or promises, { title, sub, count, thumbs, place, beside } for a preview of photos,
// { one, title, sub } for one photo shown large, { text } for a short hint, or null. It shows on hover and on keyboard focus; touch gets it from a long
// press on the same elements (AM20 Part 6), since there is no hover there. A card with `actions`
// ([{ label, primary?, run }]) says what can be done and can be reached: the pointer may move onto it, and it stays
// a moment after the pointer leaves the element.
import { esc, fmt } from "./format.mjs";
import { clearedUrls, colorOf } from "./veil.mjs";

const LONG_PRESS_MS = 450;

/**
 * @param {string} selector  the elements that have a card
 * @param {(el: Element) => object | null | Promise<object | null>} resolve
 */
export function mountHoverCard(selector, resolve) {
	const card = document.createElement("div");
	card.className = "hovercard";
	card.setAttribute("role", "tooltip");
	document.body.append(card);

	let target = null;
	let timer = 0;
	let warmUntil = 0;
	let actions = [];
	let leaving = 0;
	let lastInput = "pointer";
	const reachable = () => actions.length > 0 && card.classList.contains("on");
	const isTouchLike = () => Boolean(
		document.body?.classList?.contains("mobile")
		|| globalThis.matchMedia?.("(hover: none)")?.matches
	);

	function position(el, place, beside) {
		const r = el.getBoundingClientRect();
		const c = card.getBoundingClientRect();
		const gap = 8;
		let x;
		let y;
		if (place === "right" || place === "beside") {
			// "beside" anchors to the outside of a whole column, so the card never covers its neighbours.
			x = (place === "beside" && beside ? beside.getBoundingClientRect().right : r.right) + gap;
			y = r.top + r.height / 2 - c.height / 2;
		} else {
			x = r.left + r.width / 2 - c.width / 2;
			y = r.bottom + gap;
			if (y + c.height > innerHeight - 8) y = r.top - gap - c.height;
		}
		x = Math.min(innerWidth - c.width - 8, Math.max(8, x));
		y = Math.min(innerHeight - c.height - 8, Math.max(8, y));
		card.style.transform = `translate(${Math.round(x)}px, ${Math.round(y)}px)`;
	}

	async function show(el, trigger = "hover") {
		let info;
		try {
			info = await resolve(el);
		} catch {
			info = null;
		}
		// A hover card is drawn where no veil reaches: only photos already cleared are in it.
		if (info?.one && (await clearedUrls([info.one])).length === 0) info = { ...info, one: null, thumbs: [], count: info.count ?? 1 };
		if (info?.thumbs?.length) info = { ...info, thumbs: await clearedUrls(info.thumbs) };
		if (target !== el) return;
		if (!info) {
			hide();
			return;
		}
		// On touch/mobile, skip text-only tooltips triggered by touch or pointer/programmatic focus so they never stick.
		if (info.text && isTouchLike()) {
			if (trigger === "touch" || (trigger === "focus" && lastInput !== "keyboard") || (trigger === "hover" && lastInput === "touch")) {
				hide();
				return;
			}
		}
		if (info.text) {
			card.className = "hovercard text on";
			card.innerHTML = esc(info.text);
		} else if (info.one) {
			card.className = "hovercard one on";
			card.innerHTML = `<img class="hc-one" src="${esc(info.one)}" alt=""${colorOf(info.one) ? ` style="background:${colorOf(info.one)}"` : ""}>`
				+ (info.title || info.sub ? `<div class="hc-t"><b>${esc(info.title ?? "")}</b>${info.sub ? `<span class="hc-sub">${esc(info.sub)}</span>` : ""}</div>` : "");
			// The card is placed again once the picture has its size.
			card.querySelector("img").addEventListener("load", () => {
				if (target === el) position(el, info.place, info.beside);
			}, { once: true });
		} else {
			const count = info.count ?? 0;
			card.className = "hovercard on";
			card.innerHTML = `<div class="hc-t"><b>${esc(info.title ?? "")}</b>${info.sub ? `<span class="hc-sub">${esc(info.sub)}</span>` : ""}</div>`
				+ `<div class="hc-n">${fmt(count)} photo${count === 1 ? "" : "s"}${info.note ? ` · ${esc(info.note)}` : ""}</div>`
				+ (info.thumbs?.length ? `<div class="hc-thumbs">${info.thumbs.map((url) => `<img src="${esc(url)}" alt=""${colorOf(url) ? ` style="background:${colorOf(url)}"` : ""}>`).join("")}</div>` : "");
		}
		actions = info.text ? [] : info.actions?.filter(Boolean) ?? [];
		card.classList.toggle("act", actions.length > 0);
		if (actions.length) card.insertAdjacentHTML("beforeend", `<div class="hc-acts">${actions.map((action, i) => `<button type="button" class="btn${action.primary ? " primary" : ""}" data-hc-act="${i}">${esc(action.label)}</button>`).join("")}</div>`);
		position(el, info.place, info.beside);
	}

	function hide() {
		if (card.classList.contains("on")) warmUntil = performance.now() + 400;
		card.classList.remove("on", "act");
		target = null;
		actions = [];
		clearTimeout(timer);
		clearTimeout(leaving);
	}

	card.addEventListener("click", (e) => {
		const button = e.target.closest("[data-hc-act]");
		if (!button) return;
		const action = actions[Number(button.dataset.hcAct)];
		hide();
		action?.run();
	});

	document.addEventListener("pointerover", (e) => {
		if (e.pointerType === "touch") return;
		// On a card that can be acted on, the card stays.
		if (card.contains(e.target)) {
			clearTimeout(leaving);
			return;
		}
		const el = e.target.closest?.(selector);
		if (el === target) {
			clearTimeout(leaving);
			return;
		}
		clearTimeout(timer);
		if (!el) {
			if (reachable()) {
				clearTimeout(leaving);
				leaving = setTimeout(hide, 350);
			} else hide();
			return;
		}
		target = el;
		const warm = card.classList.contains("on") || performance.now() < warmUntil;
		timer = setTimeout(() => {
			if (target === el) show(el, "hover");
		}, warm ? 0 : 110);
	});
	// Touch: a long press shows rich preview cards; it stays until a tap elsewhere.
	document.addEventListener("pointerdown", (e) => {
		lastInput = e.pointerType === "touch" ? "touch" : "pointer";
		if (card.contains(e.target)) return;
		if (e.pointerType !== "touch") {
			hide();
			return;
		}
		hide();
		const el = e.target.closest?.(selector);
		if (!el) return;
		timer = setTimeout(() => {
			target = el;
			show(el, "touch");
		}, LONG_PRESS_MS);
	}, true);
	const cancelTouchTimer = (e) => {
		if (e.pointerType === "touch" && !card.classList.contains("on")) clearTimeout(timer);
	};
	document.addEventListener("pointermove", cancelTouchTimer);
	document.addEventListener("pointerup", cancelTouchTimer, true);
	document.addEventListener("pointercancel", cancelTouchTimer, true);
	document.addEventListener("pointerleave", hide);
	document.addEventListener("scroll", hide, true);
	document.addEventListener("keydown", (e) => {
		if (!e?.metaKey && !e?.ctrlKey && !e?.altKey) lastInput = "keyboard";
		hide();
	}, true);
	// Keyboard users get the same card on focus.
	document.addEventListener("focusin", (e) => {
		const el = e.target.closest?.(selector);
		if (!el || !e.target.matches?.(":focus-visible")) return;
		target = el;
		show(el, "focus");
	});
	document.addEventListener("focusout", (e) => {
		if (!card.contains(e.relatedTarget)) hide();
	});
}
