// The Tidy section: fix missing places and dates, or hide screenshots, social media saves, and clutter from the
// main library. Optional curation, never a queue: nothing opens by itself and a room with nothing waiting says so
// in one line. The overview is at /tidy and every room has an address of its own; a clutter pile opens in the
// Library ready to review.
import { createTidy } from "../engine/tidy.mjs";
import { mountOverview } from "./overview.mjs";
import { mountOut } from "./out-room.mjs";
import { mountWhen } from "./when-room.mjs";
import { mountWhere } from "./where-room.mjs";
import { mountScans } from "./scans-room.mjs";
import { createOwnChanges, followTidy } from "./tidy-live.mjs";

/** The rooms and their addresses: /tidy/<key>. */
const ROOMS = {
	where: mountWhere,
	when: mountWhen,
	"rough-sort": mountScans,
	clutter: mountOut,
};
const ROOM_TITLES = {
	"": "Tidy",
	where: "Where",
	when: "When",
	"rough-sort": "Rough sort",
	clutter: "Clutter",
};

/**
 * @param {HTMLElement} host
 * @param {object} context  the section context (shell/areas.mjs)
 */
export function mount(host, context) {
	let live = null;
	const tidy = createTidy(context.engine.client, { onStale: () => live?.stale(), onFresh: () => live?.fresh() });
	/** The change sets the pages made themselves: their events do not draw the page again. */
	const own = createOwnChanges();
	const app = {
		context,
		tidy,
		own,
		engine: context.engine,
		/** Goes to a page of Tidy: "" for the overview, or a room's address, with its query. */
		go: (rest, options) => context.go(rest ? `/tidy/${rest}` : "/tidy", options),
		/** Says what just happened, with its undo when the answer has one. */
		said: (message, answered, after) => context.status(message, answered ? async () => {
			await tidy.undo(answered);
			after?.();
		} : undefined),
		/** Says what was done, with an undo of the page's own. */
		saidWith: (message, undo) => context.status(message, undo),
		/** Opens a pile of photos in the Library; `choosing` makes it ready to choose from. */
		showPile: ({ title, selections, scope = {}, choosing = true }) => context.showPhotos({ scope, title, from: { label: "Tidy", path: currentPath }, selections, choosing }),
	};
	let currentPath = "/tidy";
	host.innerHTML = '<div class="td-page"></div>';
	const page = host.querySelector(".td-page");

	const pages = new Map();
	const elements = new Map();
	let current = null;

	function ensure(key) {
		if (pages.has(key)) return pages.get(key);
		const el = document.createElement("div");
		el.className = `td-view td-view-${key || "overview"}`;
		el.hidden = true;
		page.append(el);
		elements.set(key, el);
		const made = key === "" ? mountOverview(el, app) : ROOMS[key](el, app);
		pages.set(key, made);
		return made;
	}

	page.addEventListener("click", (e) => {
		const link = e.target.closest("a[data-go]");
		if (!link || e.ctrlKey || e.metaKey || e.shiftKey || e.button !== 0) return;
		e.preventDefault();
		context.go(link.dataset.go || link.getAttribute("href"));
	});

	// A change from elsewhere redraws the numbers quietly; what is listed keeps its order. Out of sight nothing is read.
	live = followTidy(context.engine.events, () => pages.get(current)?.refresh?.(), { own });

	return {
		show({ rest, params }) {
			if (rest[0] === "leave-out") {
				const query = params?.size ? `?${params}` : "";
				context.go(`/tidy/clutter${query}`, { replace: true });
				return;
			}
			if (rest[0] === "scans") {
				const query = params?.size ? `?${params}` : "";
				context.go(`/tidy/rough-sort${query}`, { replace: true });
				return;
			}
			const key = rest[0] && ROOMS[rest[0]] ? rest[0] : "";
			// The parts of the address come decoded, so each is encoded again.
			currentPath = key ? `/tidy/${rest.map(encodeURIComponent).join("/")}${params.size ? `?${params}` : ""}` : "/tidy";
			if (current !== null && current !== key) {
				pages.get(current)?.hide?.();
				elements.get(current).hidden = true;
			}
			const first = current !== key;
			current = key;
			context.setHeader?.(key ? { title: ROOM_TITLES[key] ?? "Tidy", back: { label: "Tidy", path: "/tidy" } } : { title: "Tidy" });
			page.classList.toggle("td-page-wide", key === "rough-sort");
			if (!elements.has(key)) ensure(key);
			const el = elements.get(key);
			el.hidden = false;
			if (first) host.parentElement?.scrollTo?.({ top: 0 });
			pages.get(key).show(params, first, rest);
			// A page reads itself afresh when it comes back into sight, so what changed meanwhile needs no other read.
			live.show(true);
		},
		hide() {
			pages.get(current)?.hide?.();
			live.hide();
		},
		destroy() {
			live.stop();
			for (const made of pages.values()) made.destroy?.();
		},
	};
}
