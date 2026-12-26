// "Everyone" on the People page: the people the library has named and that are in photos you can see, in circles.
// The section is always there, its chips at 0 when nobody is named. The cards are drawn only near the visible rows, so
// thousands of people scroll smoothly. People in no photo (such as those named in the files of an undone import) and
// the people you hid are listed apart at the bottom, folded until opened. When nobody is marked as you, the most
// photographed people are offered first.
import { withBasePath } from "../engine/base-path.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { importShimHtml } from "../ui/import-shim.mjs";
import { patchHtml } from "../ui/patch.mjs";
import { pagePath, personSub, yearsText } from "./model.mjs";
import { destroyHorizontalScrolls, syncHorizontalScroll } from "./hscroll.mjs";
import { usePreviews } from "./previews.mjs";
import { inCircle, windowOf } from "./virtual-window.mjs";

const FIRST_PAGE = 60;
const ME_CHOICES = 6;

/** The chips of the page and what each asks the engine for before everyone has been read. */
const FILTERS = {
	favourites: { favourites: true },
	none: { noCircle: true },
};
const chipLabel = (circle) => (circle === "favourites" ? "★ Favourites" : circle === "none" ? "In no circle" : circle);
const askFor = (circle) => ({ group: "everyone", ...(circle === "All" ? {} : FILTERS[circle] ?? { circle }) });
/** Who Everyone shows: a person you did not hide, in a photo you can see. */
const inEveryone = (person) => !person.hidden && person.photoCount > 0;

/** The groups listed apart at the bottom, folded until opened. */
/**
 * The card of a person or a pet on the People page: their portrait, name, the line under it (personSub), photos and
 * years; it opens their page, and the pencil their About tab. Everyone and Pets draw the same card.
 * @param {import("./people-page.mjs").Env} env
 * @param {object} person  as the people list gives it
 */
export function personCard(env, person) {
	const meta = [personSub(person), person.photoCount ? `${fmt(person.photoCount)} ${person.photoCount === 1 ? "photo" : "photos"}` : "No photos yet", yearsText(person.firstYear, person.lastYear)].filter(Boolean).join(" · ");
	const href = pagePath(person);
	return `<div class="pcard-w ${person.hidden ? "hid" : ""}" data-person="${esc(person.id)}"><a class="pcard" href="${esc(withBasePath(href))}" data-go="${esc(href)}"${person.photoCount ? ` data-preview-person="${esc(person.id)}"` : ""}>${env.pictures.avatar(person, 7.4, "pp-card-av")}`
		+ `<span class="nm">${person.favourite ? '<span class="pp-star" aria-label="Favourite">★</span>' : ""}${esc(person.name || "Unnamed")}</span><span class="mt">${esc(meta)}</span></a>`
		+ `<a class="pp-editbtn" href="${esc(withBasePath(`${href}?tab=about`))}" data-go="${esc(href)}?tab=about" aria-label="Edit ${esc(person.name || (person.kind === "animal" ? "this pet" : "this person"))}" title="Edit">✎</a></div>`;
}

const APART = [
	{ key: "noPhotos", title: "People with no photos", note: "Named, but in no photo in the library now: their photos were taken out, or they were added by hand.", has: (person) => !person.hidden && !(person.photoCount > 0) },
	{ key: "hidden", title: "Hidden people", note: "Kept out of everything else, with their photos.", has: (person) => Boolean(person.hidden) },
];

/**
 * @param {import("./people-page.mjs").Env} env
 * @param {{ onNaming?: (naming: object) => void }} [options]  told the page's naming counts whenever they are read
 */
export function createEveryone(env, { onNaming = () => {} } = {}) {
	const { people, index, pictures } = env;
	const el = document.createElement("div");
	el.className = "pp-slot";
	el.dataset.everyoneSlot = "";
	/** "Which one is you?", which belongs at the top of the page. */
	const meEl = document.createElement("div");
	meEl.className = "pp-slot";
	let circle = "All";
	let query = "";
	let chips = [];
	/** How many people each group apart holds, and which groups are open. */
	let groups = { noPhotos: 0, hidden: 0 };
	const open = new Set();
	/** The first people the engine answered, drawn at once; replaced by everyone once the names are read. */
	let first = [];
	let loaded = false;
	let hasMe = true;
	let naming = null;
	let ready = false;
	let grid = null;
	let frame = 0;
	let drawn = "";
	let rowHeight = 0;
	usePreviews(env);

	async function read() {
		const answer = await people.list({ ...askFor(circle), offset: 0, limit: FIRST_PAGE });
		chips = answer.chips;
		groups = answer.groups ?? groups;
		first = answer.people;
		if (circle === "All") hasMe = first.some((person) => person.isMe) || (chips.find((chip) => chip.circle === "All")?.count ?? 0) === 0;
		naming = answer.naming ?? null;
		onNaming(answer.naming);
	}

	/** Once everyone's names are read, their answer has the chips, groups and counts: no read of its own. */
	function fromIndex() {
		const meta = index.meta();
		if (!meta) return false;
		chips = meta.chips;
		groups = meta.groups ?? groups;
		first = index.all().filter(inEveryone).sort((a, b) => b.photoCount - a.photoCount).slice(0, FIRST_PAGE);
		hasMe = index.all().some((person) => person.isMe) || (chips.find((chip) => chip.circle === "All")?.count ?? 0) === 0;
		naming = meta.naming ?? null;
		onNaming(meta.naming);
		return true;
	}

	async function load() {
		if (ready) {
			await index.ready();
			if (fromIndex()) {
				loaded = true;
				render();
				return;
			}
		}
		try {
			await read();
			loaded = true;
		} catch (error) {
			if (error?.name !== "AbortError") console.error(error);
			return;
		}
		render();
		index.ready().then(() => {
			ready = true;
			if (el.isConnected) render();
		});
	}

	/** Who the current chip (and live People search, when active) shows. */
	function shown() {
		const trimmed = query.trim();
		if (trimmed) {
			if (ready && index.all().length) {
				const hits = index.search(trimmed, { limit: Infinity, hiddenExact: true });
				return circle === "All" ? hits : inCircle(hits, circle);
			}
			const needle = trimmed.toLowerCase();
			return first.filter((person) => [person.name, ...(person.alsoCalled ?? [])].filter(Boolean).some((word) => word.toLowerCase().includes(needle)));
		}
		return ready && index.all().length ? inCircle(index.all().filter(inEveryone), circle) : first;
	}

	const card = (person) => personCard(env, person);

	function meChoice() {
		if (query.trim()) return "";
		const known = index.meta() ? index.all() : first;
		if (hasMe || circle !== "All" || known.length === 0) return "";
		const top = known.filter(inEveryone).sort((a, b) => b.photoCount - a.photoCount).slice(0, ME_CHOICES);
		if (top.length === 0) return "";
		return `<section class="pp-sec"><h2 class="pg-h">Who are you?</h2><p class="pp-note">Relationships and homes are centered on you.</p><div class="pp-merow">${top.map((person) => `<button type="button" class="pp-me" data-me="${esc(person.id)}">${pictures.avatar(person, 4)}<span>${esc(person.name)}</span></button>`).join("")}</div></section>`;
	}

	/**
	 * "Which one is you?" again from everyone's names, read whenever people change while the page is shown: it is at
	 * the top of the page, in sight when Everyone is not.
	 */
	let drawnMeHtml = "";
	let drawnSlice = "";

	function drawMe() {
		const meta = index.meta();
		if (!meta) return;
		hasMe = index.all().some((person) => person.isMe) || (meta.chips?.find((chip) => chip.circle === "All")?.count ?? 0) === 0;
		const nextMe = meChoice();
		if (nextMe !== drawnMeHtml) {
			drawnMeHtml = nextMe;
			patchHtml(meEl, nextMe);
		}
	}

	function render() {
		if (!loaded) return;
		const nextMe = meChoice();
		if (nextMe !== drawnMeHtml) {
			drawnMeHtml = nextMe;
			patchHtml(meEl, nextMe);
		}
		const chip = (entry) => `<button type="button" data-circle="${esc(entry.circle)}" class="${circle === entry.circle ? "on" : ""}" aria-pressed="${circle === entry.circle}">${esc(chipLabel(entry.circle))} <span>${fmt(entry.count)}</span></button>`;
		const trimmed = query.trim();
		const list = trimmed ? shown() : null;
		const emptyAll = !trimmed && circle === "All" && (chips.find((entry) => entry.circle === "All")?.count ?? 0) === 0;
		const hasPendingNaming = Boolean((naming?.recurringGroups ?? 0) > 0 || (naming?.facesToConfirm ?? 0) > 0 || (naming?.samePerson ?? 0) > 0);
		const searchStatusMarkup = trimmed
			? list.length > 0
				? `<p class="pp-search-status" data-search-status>Showing ${fmt(list.length)} ${list.length === 1 ? "person" : "people"} matching “${esc(trimmed)}” · <button type="button" class="linkbtn" data-clear-search>Clear</button></p>`
				: `<p class="pp-note pp-search-empty" data-search-status>No people match “${esc(trimmed)}”. <button type="button" class="linkbtn" data-clear-search>Clear</button></p>`
			: "";
		const emptyMarkup = !emptyAll
			? ""
			: env.context?.importWatch?.isActive?.() && !hasPendingNaming
				? importShimHtml({ kind: "people", message: "Import in progress. People appear here as faces and names are read." })
				: '<p class="pp-note" data-none>Nobody here yet. People appear here as the faces in your photos are read and named. <button type="button" class="linkbtn" data-add-photos>Add to library</button></p>';
		const prevGrid = el.querySelector("[data-grid]");
		const prevPadTop = prevGrid?.style.paddingTop ?? "";
		const prevPadBottom = prevGrid?.style.paddingBottom ?? "";
		const apartHtml = trimmed
			? ""
			: APART.filter((group) => groups[group.key] > 0).map((group) => `<section class="pp-sec pp-apart" data-apart="${group.key}"><button type="button" class="pp-apart-h" data-fold="${group.key}" aria-expanded="${open.has(group.key)}">`
				+ '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M6 3.5 10.5 8 6 12.5" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/></svg>'
				+ `<span>${esc(group.title)}</span><span class="pp-apart-n">${fmt(groups[group.key])}</span></button>`
				+ `<div class="pp-apart-body"${open.has(group.key) ? "" : " hidden"}><p class="pp-note">${esc(group.note)}</p><div class="people-grid" data-key="apart-grid-${group.key}" data-apart-grid data-keep></div></div></section>`).join("");
		const nextHtml = `<section class="pp-sec" data-key="everyone-main"><div class="pp-h"><h2 class="pg-h">Everyone</h2><div class="hscroll-wrap pp-circles-wrap" data-key="everyone-circles"><span class="seg pp-circles" role="group" aria-label="Circles">${chips.map(chip).join("")}</span></div></div>`
			+ searchStatusMarkup
			+ '<div class="people-grid" data-key="everyone-grid" data-grid data-keep></div>'
			+ emptyMarkup
			+ "</section>"
			+ apartHtml;
		patchHtml(el, nextHtml);
		syncHorizontalScroll(el.querySelector(".pp-circles"), {
			surface: "var(--bg)",
			compact: true,
			labelLeft: "Previous circles",
			labelRight: "More circles",
		});
		grid = el.querySelector("[data-grid]");
		if (grid && grid === prevGrid) {
			if (prevPadTop) grid.style.paddingTop = prevPadTop;
			if (prevPadBottom) grid.style.paddingBottom = prevPadBottom;
		} else {
			drawn = "";
			drawnSlice = "";
		}
		for (const group of APART) if (open.has(group.key)) drawApart(group);
		paint();
	}

	/** Draws the cards near the visible rows, with empty space where the others would be. */
	function paint() {
		frame = 0;
		if (!grid?.isConnected) return;
		const list = shown();
		const scroller = el.closest(".area-host") ?? document.scrollingElement;
		const style = getComputedStyle(grid);
		const columns = Math.max(1, style.gridTemplateColumns.split(" ").filter(Boolean).length);
		// The height of a row is measured on the first row drawn; every card has the same height.
		if (!rowHeight && list.length) {
			patchHtml(grid, list.slice(0, columns).map(card).join(""));
			rowHeight = (grid.querySelector(".pcard-w")?.offsetHeight ?? 0) + (parseFloat(style.rowGap) || 0);
		}
		if (!rowHeight) {
			if (grid.innerHTML) patchHtml(grid, "");
			drawn = "";
			drawnSlice = "";
			return;
		}
		const box = grid.getBoundingClientRect();
		const view = scroller === document.scrollingElement ? { top: 0, height: innerHeight } : scroller.getBoundingClientRect();
		const range = windowOf({ count: list.length, columns, rowHeight, above: view.top - box.top, viewport: view.height, spare: 2 });
		const key = `${circle}:${query.trim()}:${list.length}:${columns}:${range.first}:${range.last}`;
		const sliceHtml = list.slice(range.first, range.last).map(card).join("");
		if (key === drawn && sliceHtml === drawnSlice) return;
		drawn = key;
		drawnSlice = sliceHtml;
		grid.style.paddingTop = `${range.before}px`;
		grid.style.paddingBottom = `${range.after}px`;
		patchHtml(grid, sliceHtml);
	}

	/** Draws the cards of a group apart, from the names read, else from the engine. */
	async function drawApart(group) {
		const target = el.querySelector(`[data-apart="${group.key}"] [data-apart-grid]`);
		if (!target) return;
		let list = ready && index.all().length ? index.all().filter(group.has) : null;
		if (!list) {
			try {
				list = (await people.list({ group: group.key, offset: 0, limit: 400 })).people;
			} catch (error) {
				if (error?.name !== "AbortError") console.error(error);
				return;
			}
		}
		if (target.isConnected) patchHtml(target, [...list].sort((a, b) => (a.name || "").localeCompare(b.name || "")).map(card).join(""));
	}

	const later = () => {
		if (!frame) frame = requestAnimationFrame(paint);
	};

	const onClick = async (event) => {
		const button = event.target.closest("button");
		if (!button) return;
		if (button.dataset.fold) {
			const key = button.dataset.fold;
			const opening = !open.has(key);
			if (opening) open.add(key);
			else open.delete(key);
			button.setAttribute("aria-expanded", String(opening));
			button.parentElement.querySelector(".pp-apart-body").hidden = !opening;
			if (opening) drawApart(APART.find((group) => group.key === key));
		} else if (button.dataset.clearSearch !== undefined) {
			if (typeof env.context?.clearSearch === "function") {
				env.context.clearSearch();
			} else {
				query = "";
				drawn = "";
				drawnSlice = "";
				if (loaded) render();
			}
		} else if (button.dataset.addPhotos !== undefined) {
			env.context.addPhotos();
		} else if (button.dataset.openActivity !== undefined) {
			env.context.go("/activity");
		} else if (button.dataset.circle) {
			circle = button.dataset.circle;
			if (ready) render();
			else await load();
		} else if (button.dataset.me) {
			const person = index.get(button.dataset.me) ?? first.find((entry) => entry.id === button.dataset.me);
			try {
				const answer = await people.setMe(button.dataset.me, "people_page");
				env.say(`${person?.name ?? "That person"} is you`, answer?.changeSetId ? async () => {
					await people.undo(answer.changeSetId);
					await index.load();
					await load();
				} : null);
				await index.load();
				await load();
			} catch (error) {
				env.say(`Not saved. ${error.message}`);
			}
		}
	};
	el.addEventListener("click", onClick);
	meEl.addEventListener("click", onClick);
	// The cards drawn follow the scrolling; nothing waits for it.
	document.addEventListener("scroll", later, { capture: true, passive: true });
	const resized = () => {
		rowHeight = 0;
		drawn = "";
		later();
	};
	window.addEventListener("resize", resized);

	const stopImportWatch = env.context?.importWatch?.subscribe?.(() => {
		if (!loaded || !el.isConnected) return;
		const emptyAll = circle === "All" && (chips.find((entry) => entry.circle === "All")?.count ?? 0) === 0;
		if (emptyAll || el.querySelector("[data-none], .import-shim")) render();
	});

	return {
		el,
		meEl,
		load,
		drawMe,
		setQuery(next) {
			const value = String(next ?? "");
			if (value === query) return;
			query = value;
			drawn = "";
			drawnSlice = "";
			if (loaded) render();
		},
		getQuery: () => query,
		repaint() {
			rowHeight = 0;
			drawn = "";
			paint();
		},
		destroy() {
			stopImportWatch?.();
			destroyHorizontalScrolls(el);
			document.removeEventListener("scroll", later, { capture: true });
			window.removeEventListener("resize", resized);
			cancelAnimationFrame(frame);
		},
	};
}
