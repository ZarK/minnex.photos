// The search field (FR-11-001): typing offers the filter values whose label
// matches, a picture search by the words ("Photos showing …") and the photos with the words written in them.
// Choosing a value filters; choosing a search ranks the library by how well each photo matches.
import { engine } from "../engine/index.mjs";
import { esc, fmt } from "../ui/format.mjs";

const TYPING_PAUSE_MS = 120;
const DEFAULT_PLACEHOLDER = "Search people, places, dates, cameras…";

/**
 * @param {HTMLElement} el  the search box's element, kept across top bar redraws
 * @param {{ view: () => object, onValue: (dimension: string, nodeId: string) => void, onSearch: (search: { kind: string, value: string, label: string }) => void }} hooks
 */
export function mountSearch(el, hooks) {
	el.classList.add("gsearch");
	el.innerHTML = `<label class="search"><span aria-hidden="true">⌕</span><input id="gq" type="search" placeholder="${DEFAULT_PLACEHOLDER}" autocomplete="off" aria-label="Search" aria-controls="gq-suggest" aria-expanded="false"></label>`
		+ '<div class="suggest" id="gq-suggest" role="listbox" hidden></div>';
	const input = el.querySelector("input");
	const box = el.querySelector(".suggest");
	let rows = [];
	let highlighted = 0;
	let timer = 0;
	let asked = 0;
	/** Optional page-specific search mode (e.g. instant People filter on /people). */
	let pageMode = null;

	function show(open) {
		box.hidden = !open;
		input.setAttribute("aria-expanded", String(open));
	}

	function render() {
		box.innerHTML = rows.length
			? rows.map((row, i) => {
				const cls = i === highlighted ? "hi" : "";
				const attrs = `type="button" role="option" class="${cls}" data-sugg="${i}" aria-selected="${i === highlighted}"`;
				if (row.kind === "local") return `<button ${attrs}><span class="dimtag">${esc(row.chipTag ?? "Person")}</span><span>${esc(row.label)}</span><span class="cnt">${row.count != null ? fmt(row.count) : ""}</span></button>`;
				if (row.kind === "librarySearch") return `<button ${attrs}><span class="dimtag">Library</span><span>Search library photos for “${esc(row.text)}”</span><span class="cnt">⌕</span></button>`;
				if (row.kind === "text") return `<button ${attrs}><span class="dimtag">Text</span><span>Text in photo: “${esc(row.text)}”</span><span class="cnt">${fmt(row.count)}</span></button>`;
				if (row.kind === "photos") {
					return row.available
						? `<button ${attrs}><span class="dimtag">Photos</span><span>showing “${esc(row.text)}”</span><span class="cnt">⌕</span></button>`
						: `<div class="zempty">${esc(row.reason ?? "Picture search is not ready yet.")}</div>`;
				}
				return `<button ${attrs}><span class="dimtag">${esc(row.chipTag ?? "")}</span><span>${esc(row.label)}</span><span class="cnt">${fmt(row.count)}</span></button>`;
			}).join("")
			: '<div class="zempty">Nothing matches.</div>';
		show(true);
	}

	function localRowsOf(text) {
		if (!pageMode?.localRows) return [];
		return pageMode.localRows(text) ?? [];
	}

	async function suggest() {
		const text = input.value.trim();
		const local = text.length > 0 ? localRowsOf(text) : [];
		if (text.length < 2) {
			if (local.length > 0) {
				rows = local;
				highlighted = 0;
				render();
			} else {
				rows = [];
				show(false);
			}
			return;
		}
		if (pageMode?.localOnly) {
			rows = local;
			highlighted = 0;
			if (rows.length > 0) render();
			else show(false);
			return;
		}
		const request = ++asked;
		try {
			const answer = await engine.library.suggest(text, hooks.view());
			if (request !== asked) return;
			const remote = answer.rows ?? [];
			if (local.length > 0) {
				// Keep local page matches first, then non-duplicate library suggestions.
				const hasRemotePhotos = remote.some((row) => row.kind === "photos");
				const keptLocal = hasRemotePhotos ? local.filter((row) => row.kind !== "librarySearch") : local;
				const localIds = new Set(keptLocal.map((row) => row.nodeId).filter(Boolean));
				rows = [...keptLocal, ...remote.filter((row) => !row.nodeId || !localIds.has(row.nodeId))];
			} else {
				rows = remote;
			}
			highlighted = Math.max(0, rows.findIndex((row) => row.kind !== "photos" || row.available));
			render();
		} catch (error) {
			if (error?.name !== "AbortError" && request === asked) {
				if (local.length > 0) {
					rows = local;
					highlighted = 0;
					render();
				} else {
					rows = [];
					box.innerHTML = `<div class="zempty">${esc(error.message)}</div>`;
					show(true);
				}
			}
		}
	}

	function pick(index) {
		const row = rows[index];
		if (!row || (row.kind === "photos" && !row.available)) return;
		input.value = "";
		rows = [];
		show(false);
		if (row.kind === "local") {
			pageMode?.onClear?.();
			pageMode?.onPickLocal?.(row);
			return;
		}
		if (row.kind === "librarySearch") {
			pageMode?.onClear?.();
			hooks.onSearch({ kind: "photos", value: row.text, label: `Showing “${row.text}”` });
			return;
		}
		pageMode?.onClear?.();
		if (row.kind === "text") hooks.onSearch({ kind: "textInPhotos", value: row.text, label: `Text “${row.text}”` });
		else if (row.kind === "photos") hooks.onSearch({ kind: "photos", value: row.text, label: `Showing “${row.text}”` });
		else {
			hooks.onValue(row.dimension, row.nodeId);
			// Stay in the search field when refining filters inside the Library.
			if (!pageMode) input.focus();
		}
	}

	input.addEventListener("input", () => {
		const text = input.value;
		pageMode?.onInput?.(text);
		const trimmed = text.trim();
		if (pageMode?.localRows) {
			const local = trimmed.length > 0 ? localRowsOf(trimmed) : [];
			if (local.length > 0) {
				rows = local;
				highlighted = 0;
				render();
			} else if (trimmed.length < 2) {
				rows = [];
				show(false);
			}
		}
		clearTimeout(timer);
		timer = setTimeout(suggest, TYPING_PAUSE_MS);
	});
	input.addEventListener("keydown", (e) => {
		if (e.key === "ArrowDown" || e.key === "ArrowUp") {
			if (rows.length === 0) return;
			e.preventDefault();
			// The first and the last row are where the arrows stop.
			highlighted = Math.min(rows.length - 1, Math.max(0, highlighted + (e.key === "ArrowDown" ? 1 : -1)));
			render();
		} else if (e.key === "Enter") {
			e.preventDefault();
			if (rows.length > 0) pick(highlighted);
			else if (pageMode?.onSubmit) {
				const text = input.value.trim();
				if (text) {
					input.value = "";
					show(false);
					pageMode.onSubmit(text);
				}
			}
		} else if (e.key === "Escape") {
			// Escape empties the field and closes the list; the field keeps the focus for the next words.
			input.value = "";
			rows = [];
			show(false);
			pageMode?.onInput?.("");
			pageMode?.onClear?.();
		}
	});
	// "/" anywhere outside a field goes to the search.
	document.addEventListener("keydown", (e) => {
		if (e.key !== "/" || e.ctrlKey || e.metaKey || e.altKey || input.offsetParent === null) return;
		if (e.target instanceof HTMLElement && (e.target.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(e.target.tagName))) return;
		e.preventDefault();
		input.focus();
	});
	input.addEventListener("focus", () => {
		if (rows.length > 0) show(true);
	});
	input.addEventListener("blur", () => setTimeout(() => show(false), 150));
	// Pointer down keeps the focus in the field, so a tap on a row is not lost to the blur.
	box.addEventListener("pointerdown", (e) => e.preventDefault());
	box.addEventListener("click", (e) => {
		const button = e.target.closest("[data-sugg]");
		if (button) pick(Number(button.dataset.sugg));
	});

	return Object.freeze({
		setMode(nextMode) {
			clearTimeout(timer);
			timer = 0;
			asked += 1;
			if (pageMode && pageMode !== nextMode && input.value) {
				input.value = "";
				pageMode.onInput?.("");
				pageMode.onClear?.();
			}
			pageMode = nextMode ?? null;
			const nextPlaceholder = pageMode?.placeholder ?? DEFAULT_PLACEHOLDER;
			input.placeholder = nextPlaceholder;
			input.setAttribute?.("placeholder", nextPlaceholder);
			rows = [];
			highlighted = 0;
			box.innerHTML = "";
			show(false);
		},
		clear() {
			clearTimeout(timer);
			timer = 0;
			asked += 1;
			input.value = "";
			rows = [];
			highlighted = 0;
			box.innerHTML = "";
			show(false);
			pageMode?.onInput?.("");
			pageMode?.onClear?.();
		},
	});
}
