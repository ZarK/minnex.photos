// Continuous utility-scored "Review faces" modal: deals one viewport-fitted batch at a time (zero vertical scrolling)
// across named people/pets and recurring unnamed clusters, with all visible faces preselected by default so common
// batches confirm in one click or Enter while exceptions uncheck or reassign directly.
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { TILE_PIXELS } from "./faces.mjs";
import { FACE_UNDO, matchScore, matchWidth, scoreTitle } from "./faces-model.mjs";
import { openFaceView } from "./face-view.mjs";
import { monthYearText, reasonsText } from "./model.mjs";
import { openPhotoFaces } from "./photo-faces.mjs";
import { candidatePillsHtml, chosenId, mountPicker, mountReassignPicker } from "./picker.mjs";
import { createReviewSelection, namedSecondaryTargets, reviewBatchCapacity, unnamedSummaryText } from "./review-faces-model.mjs";
import { enableSweep } from "./sweep.mjs";

const LOOK_ICON = '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" aria-hidden="true"><circle cx="7" cy="7" r="4.5"/><path d="M10.5 10.5 14 14"/></svg>';

/**
 * Opens the continuous Review faces modal.
 * @param {object} options
 * @param {import("./people-page.mjs").Env} options.env
 * @param {string | null} [options.personId]  optional person or pet id to scope review batches ("Quick review <Name>")
 * @param {string | null} [options.personName]  optional display name when scoped to one person/pet
 * @param {string | null} [options.groupId]  optional unknown cluster id to scope review to one unknown group
 * @param {(changed: boolean) => void} [options.onClosed]  called when the modal closes
 */
export function openReviewFacesModal({ env, personId = null, personName = null, groupId = null, onClosed = null }) {
	const { people, index, pictures } = env;
	let closed = false;
	let changed = false;
	let busy = false;
	let activeGroupId = groupId;
	let batch = null;
	let selection = null;
	let picker = null;
	let namedElseOpen = false;
	let namedElsePicker = null;
	let namedElseCands = [];
	let togetherEntries = [];
	let sweep = null;
	let loadSeq = 0;
	let lastCapacity = reviewBatchCapacity({ width: globalThis.innerWidth, height: globalThis.innerHeight });
	/** Session-skipped batch keys ("person:<id>" or "group:<id>"). */
	const skippedKeys = [];
	/** Undo stack for actions committed inside this modal session. */
	const undoStack = [];

	const defaultTitle = () => (personName ? `Quick review ${personName}` : groupId ? "Who is this?" : "Review faces");

	function closeNamedElse() {
		namedElseOpen = false;
		namedElseCands = [];
		namedElsePicker?.destroy();
		namedElsePicker = null;
	}

	const modal = openModal({
		title: defaultTitle(),
		className: "pp-sheet pp-review-modal",
		onClose: () => {
			closed = true;
			document.removeEventListener("keydown", onKey);
			globalThis.removeEventListener?.("keydown", onEscapeCapture, true);
			picker?.destroy();
			picker = null;
			closeNamedElse();
			sweep?.stop();
			sweep = null;
			onClosed?.(changed);
		},
	});

	const closeBtn = modal.el.querySelector("[data-modal-close]");
	closeBtn?.insertAdjacentHTML("beforebegin", '<button type="button" class="linkbtn pp-rv-undo" data-rv-undo hidden></button>');
	const undoBtn = modal.el.querySelector("[data-rv-undo]");

	const measure = () => {
		lastCapacity = reviewBatchCapacity({
			width: globalThis.innerWidth || 1440,
			height: globalThis.innerHeight || 900,
		});
		return lastCapacity;
	};

	const paintUndoHeader = () => {
		const top = undoStack.at(-1);
		undoBtn.hidden = !top;
		undoBtn.disabled = busy;
		if (top) undoBtn.textContent = `Undo ${top.label}`;
	};

	async function loadNext() {
		const mine = ++loadSeq;
		const cap = measure();
		picker?.destroy();
		picker = null;
		closeNamedElse();
		togetherEntries = [];
		sweep?.stop();
		sweep = null;
		batch = null;
		selection = null;
		modal.setTitle(defaultTitle(), "Finding the best next batch…");
		modal.body.innerHTML = '<div class="pp-rv-loading"><p class="pp-wait">Preparing the next batch…</p></div>';
		modal.foot.innerHTML = "";
		paintUndoHeader();
		let next;
		try {
			[next] = await Promise.all([
				people.nextReviewBatch({
					maxFaces: cap.maxFaces,
					personId: personId ?? undefined,
					groupId: activeGroupId ?? undefined,
					skippedKeys: skippedKeys.length ? [...skippedKeys] : undefined,
				}),
				index.ready?.() ?? Promise.resolve(),
			]);
		} catch (error) {
			if (mine !== loadSeq || closed) return;
			if (groupId && error?.status === 404) {
				if (changed) {
					modal.close();
					return;
				}
				changed = true;
				modal.setTitle(defaultTitle(), "");
				modal.body.innerHTML = '<div class="pp-rv-empty"><p class="pp-wait">These faces are grouped differently now. Close this and open them again.</p></div>';
				modal.foot.innerHTML = '<button type="button" class="btn primary" data-modal-close>Close</button>';
				paintUndoHeader();
				return;
			}
			modal.setTitle(defaultTitle(), "");
			modal.body.innerHTML = `<div class="pp-rv-empty"><h3>Could not load faces</h3><p class="pp-note">${esc(error.message)}</p></div>`;
			modal.foot.innerHTML = '<button type="button" class="btn primary" data-rv-retry>Try again</button><button type="button" class="btn" data-modal-close>Close</button>';
			paintUndoHeader();
			return;
		}
		if (mine !== loadSeq || closed) return;
		batch = next;
		if (!batch || batch.kind === "empty" || (batch.kind === "unnamed" && !batch.group) || (batch.kind === "named" && !batch.person)) {
			if (groupId && changed && skippedKeys.length === 0) {
				modal.close();
				return;
			}
			drawEmpty();
			return;
		}
		// Keep visible count strictly bounded by viewport capacity so zero vertical scrolling occurs.
		const tiles = (batch.tiles ?? []).slice(0, cap.maxFaces);
		batch = { ...batch, tiles };
		selection = createReviewSelection(tiles);
		drawBatch();
	}

	function tileHtml(tile, number) {
		const selected = selection.has(tile.faceId);
		const copies = (tile.twins?.length ?? 0) + 1;
		const date = "capturedAt" in tile ? `<span class="pp-fdate">${esc(monthYearText(tile.capturedAt))}</span>` : "";
		const look = tile.minnexItemId
			? `<button type="button" class="pp-look" data-rv-look="${esc(tile.faceId)}" aria-label="View in photo" title="View in photo">${LOOK_ICON}</button>`
			: "";
		const other = batch.kind === "named" && tile.looksLike
			? {
				id: tile.looksLike.personId,
				name: tile.looksLike.name || index.get(tile.looksLike.personId)?.name || "",
				shortName: tile.looksLike.shortName || index.get(tile.looksLike.personId)?.shortName || tile.looksLike.name || "",
			}
			: null;
		const pill = other?.name
			? `<span class="pp-tile-acts"><button type="button" class="pp-more" data-rv-move="${esc(tile.faceId)}|${esc(other.id)}" title="Looks like ${esc(other.name)}: assign there">${esc(other.shortName || other.name)}?</button></span>`
			: "";
		const fit = batch.kind === "named" && typeof tile.likeness === "number"
			? `<span class="pp-fc"><span class="pp-fitrow"><span class="pp-fitbar" aria-hidden="true"><b style="width:${matchWidth(tile.likeness)}%"></b></span><span class="pp-score" title="${esc(scoreTitle(batch.person.shortName || batch.person.name, batch.person.kind === "animal" ? "animal" : "person"))}">${matchScore(tile.likeness)}</span></span></span>`
			: "";
		return `<span class="pp-fw${selected ? " sel" : ""}" data-rv-fw="${esc(tile.faceId)}">`
			+ `<button type="button" class="pp-face" data-rv-face="${esc(tile.faceId)}" aria-pressed="${selected}" aria-label="Face ${number}${copies > 1 ? `, ${copies} copies` : ""}">`
			+ `<i>${pictures.faceImage(tile.faceId, batch.kind === "named" ? batch.person.id : undefined, TILE_PIXELS)}</i>${date}${fit}`
			+ `${copies > 1 ? `<em class="pp-twins" title="${copies} copies, versions or burst frames of this photo">×${copies}</em>` : ""}`
			+ `<span class="pp-fd"></span></button>${look}${pill}</span>`;
	}

	function drawEmpty() {
		picker?.destroy();
		picker = null;
		closeNamedElse();
		sweep?.stop();
		sweep = null;
		modal.setTitle(defaultTitle(), "All caught up");
		const skippedCount = skippedKeys.length;
		const skippedNote = skippedCount > 0
			? `You skipped ${fmt(skippedCount)} ${skippedCount === 1 ? "batch" : "batches"} during this session.`
			: "No more faces are waiting for review right now.";
		const reviewSkippedHtml = skippedCount > 0
			? `<button type="button" class="btn" data-rv-review-skipped>Review skipped (${fmt(skippedCount)})</button>`
			: "";
		modal.body.innerHTML = `<div class="pp-rv-empty"><h3>All caught up</h3><p class="pp-note">${skippedNote}</p></div>`;
		modal.foot.innerHTML = `<button type="button" class="btn primary" data-modal-close>Done</button>${reviewSkippedHtml}`;
		paintUndoHeader();
		modal.el.querySelector(".app-modal-box")?.focus?.({ preventScroll: true });
	}

	function bindSweep() {
		sweep?.stop();
		sweep = null;
		const gridEl = modal.body.querySelector("[data-rv-grid]");
		if (!gridEl) return;
		sweep = enableSweep(gridEl, {
			scroller: modal.body,
			tileSelector: "button[data-rv-face]",
			idOf: (element) => element.dataset.rvFace,
			tiles: () => [...gridEl.querySelectorAll("button[data-rv-face]:not(:disabled)")],
			isChosen: (id) => Boolean(selection?.has(id)),
			apply: (ids, on) => {
				if (!selection) return;
				selection.set(ids, on);
				paintSelection();
			},
		});
	}

	function renderNamedElseCandidates() {
		const host = modal.foot.querySelector("[data-rv-else-cands]");
		if (!host) return;
		host.innerHTML = candidatePillsHtml(namedElseCands, { index, pictures, dataAttr: "data-rv-else-person" });
	}

	function openNamedElse() {
		if (!batch || batch.kind !== "named" || !selection || selection.order.length === 0 || busy) return;
		const person = batch.person;
		const targets = namedSecondaryTargets(selection);
		namedElseOpen = true;
		namedElseCands = [];
		paintSelection();
		const host = modal.foot.querySelector("[data-rv-else-picker]");
		if (host) {
			const seq = loadSeq;
			namedElsePicker?.destroy();
			namedElsePicker = mountReassignPicker({
				host,
				index,
				pictures,
				people,
				targetFaceIds: targets.ids,
				aboutPersonId: person.id,
				excludeIds: [person.id],
				kind: person.kind === "animal" ? "animal" : "person",
				species: person.kind === "animal" ? person.species ?? null : null,
				onChoose: (choice) => actOnNamedTargets("move", { choice }),
				onCandidates: (list) => {
					if (seq !== loadSeq || !namedElseOpen || closed) return;
					namedElseCands = list;
					renderNamedElseCandidates();
				},
			});
		}
	}

	function paintUnnamedChrome() {
		if (!batch || batch.kind !== "unnamed") return;
		const group = batch.group;
		const animal = group.kind === "animal";
		const count = batch.tiles.length;
		const pillText = `${animal ? "Unnamed pet" : "Unnamed person"} in ${fmt(group.itemCount)} ${group.itemCount === 1 ? "photo" : "photos"} (showing ${fmt(count)} clearest)`;
		modal.setTitle(groupId ? (animal ? "Which pet is this?" : "Who is this?") : "Review faces", pillText);
		const note = modal.body.querySelector(".pp-rv-ptext .pp-note");
		if (note) note.textContent = unnamedSummaryText(group, count);
	}

	function drawBatch() {
		sweep?.stop();
		sweep = null;
		picker?.destroy();
		picker = null;
		closeNamedElse();
		const cap = lastCapacity;
		const tiles = batch.tiles;
		const cols = Math.min(cap.cols, Math.max(2, tiles.length));
		modal.body.style.setProperty("--rv-cols", String(cols));
		modal.body.style.setProperty("--rv-face", `${cap.facePx}px`);

		if (batch.kind === "named") {
			const person = batch.person;
			const first = person.shortName || person.name;
			const pillText = personId
				? `Showing strongest ${fmt(tiles.length)} of ${fmt(batch.totalSuggestedForPerson)} unassigned faces`
				: `Most useful matches first, sized to your window (${fmt(cap.maxFaces)} per batch)`;
			modal.setTitle("Review faces", pillText);
			const avatarHtml = pictures.avatar(index.get(person.id) ?? { name: person.name, portrait: person.portrait }, 2.75);
			const tilesHtml = tiles.map((tile, i) => tileHtml(tile, i + 1)).join("");
			const heading = tiles.length === 1
				? `Is this ${esc(person.name)}?`
				: `Are these ${esc(person.name)}?`;
			const noteHtml = tiles.length === 1
				? `This face starts selected for one-click confirmation. Uncheck it if it is not ${esc(first)}, or use the actions below to remove, reassign, or ignore it.`
				: `All ${fmt(tiles.length)} faces on screen start selected for one-click confirmation. Uncheck any face that is not ${esc(first)}, or use the actions below to remove, reassign, or ignore them.`;
			modal.body.innerHTML = `<div class="pp-rv-wrap"><div class="pp-rv-prompt pp-rv-prompt-named">${avatarHtml}<div class="pp-rv-ptext"><h3>${heading}</h3><p class="pp-note">${noteHtml}</p></div></div><div class="pp-faces pp-rv-grid" data-rv-grid>${tilesHtml}</div></div>`;
			modal.foot.innerHTML = '<button type="button" class="btn primary" data-rv-confirm></button>'
				+ '<button type="button" class="btn" data-rv-skip>Skip for now</button>'
				+ '<span class="pp-rv-finfo" data-rv-finfo role="status" aria-live="polite"></span>'
				+ '<button type="button" class="linkbtn" data-rv-selectall hidden></button>'
				+ '<button type="button" class="linkbtn" data-rv-uncheckall hidden>Uncheck all</button>'
				+ '<span class="pp-rv-funcheck" data-rv-funcheck aria-live="polite"></span>'
				+ `<div class="pp-rv-other" data-rv-other><span class="pp-rv-scope" data-rv-scope></span><button type="button" class="btn" data-rv-not>Not ${esc(first)}</button><button type="button" class="btn" data-rv-else aria-expanded="false">Someone else…</button><button type="button" class="btn" data-rv-named-ignore title="Ignored faces will not be suggested again">Ignore</button><button type="button" class="btn" data-rv-named-notface title="A statue, a picture, or a pattern">Not a face</button></div>`
				+ '<div class="pp-rv-else-pop" data-rv-else-pop hidden><span class="pp-sbar-pop-title" data-rv-else-title></span><span class="pp-fcands" data-rv-else-cands></span><div class="pp-else" data-rv-else-picker></div><button type="button" class="linkbtn" data-rv-else-close>Cancel</button></div>';
			bindSweep();
			paintSelection();
			modal.el.querySelector(".app-modal-box")?.focus?.({ preventScroll: true });
			return;
		}

		// Unnamed recurring cluster (or explicit groupId cluster)
		const group = batch.group;
		const animal = group.kind === "animal";
		const names = index.firstNames?.() ?? new Map();
		const allCandidates = batch.candidates ?? [];
		const candidates = allCandidates.slice(0, 3);
		togetherEntries = [];
		const candHtml = candidates.map((candidate) => {
			const togetherReason = (candidate.reasons ?? []).find((reason) => reason.kind === "together");
			const otherReasons = (candidate.reasons ?? []).filter((reason) => reason.kind !== "together");
			const otherText = reasonsText({ ...candidate, reasons: otherReasons }, names);
			const togetherText = togetherReason ? `Already in ${fmt(togetherReason.itemCount)} of these photos` : "";
			const meta = [otherText, togetherText].filter(Boolean).join(" · ");
			const btnHtml = `<button type="button" class="pp-cand pp-rv-cand" data-rv-cand="${esc(candidate.personId)}">${pictures.avatar(index.get(candidate.personId) ?? { name: candidate.name }, 1.5)}<span><b>${esc(candidate.name ?? "")}</b>${meta ? `<small>${esc(meta)}</small>` : ""}</span></button>`;
			if (!togetherReason?.minnexItemIds?.length) return btnHtml;
			const shortName = index.get(candidate.personId)?.shortName || index.get(candidate.personId)?.name || candidate.name || "";
			togetherEntries.push({ personId: candidate.personId, name: shortName, reason: togetherReason });
			const note = `${shortName} is already named in ${fmt(togetherReason.itemCount)} of these photos`;
			return `<span class="pp-named-too">${btnHtml}<button type="button" class="linkbtn" data-rv-together="${esc(candidate.personId)}" title="${esc(note)}" aria-label="${esc(`${note}. Check those faces`)}">Check those faces</button></span>`;
		}).join("");
		const candRowHtml = candHtml ? `<span class="pp-rv-clabel">One-click suggestions:</span><div class="pp-rv-cands">${candHtml}</div>` : "";
		const tilesHtml = tiles.map((tile, i) => tileHtml(tile, i + 1)).join("");

		modal.body.innerHTML = `<div class="pp-rv-wrap"><div class="pp-rv-prompt"><div class="pp-rv-ptext"><h3>${animal ? "Which pet is this?" : "Who is this?"}</h3><p class="pp-note">${esc(unnamedSummaryText(group, tiles.length))}</p></div></div><div class="pp-faces pp-rv-grid" data-rv-grid>${tilesHtml}</div><div class="pp-rv-namebar">${candRowHtml}<div class="pp-rv-picker" data-rv-picker></div><button type="button" class="btn primary" data-rv-namebtn></button></div></div>`;

		const skipOrClose = groupId
			? '<button type="button" class="btn" data-modal-close>Close</button>'
			: '<button type="button" class="btn" data-rv-skip>Skip for now</button>';
		const apartLabel = animal ? "Not the same animal" : "Not the same person";
		modal.foot.innerHTML = `<button type="button" class="btn" data-rv-unknown>${animal ? "I do not know this pet" : "I don’t know this person"}</button><button type="button" class="btn" data-rv-apart hidden title="Uncheck faces that belong to a different ${animal ? "pet" : "person"}, then split them apart">${apartLabel}</button><button type="button" class="btn" data-rv-notface>Not a face</button>${skipOrClose}<span class="pp-rv-finfo" data-rv-finfo role="status" aria-live="polite"></span><button type="button" class="linkbtn" data-rv-selectall hidden></button><button type="button" class="linkbtn" data-rv-uncheckall hidden>Uncheck all</button>`;

		const pickerHost = modal.body.querySelector("[data-rv-picker]");
		picker = pickerHost
			? mountPicker(pickerHost, {
				index,
				pictures,
				label: animal ? "Pet name" : "Person name",
				placeholder: animal ? "Type a pet name…" : "Type a name or pick from Contacts…",
				onChoose: (choice) => nameUnnamed(choice),
				kind: animal ? "animal" : "person",
				species: group.species ?? null,
			})
			: null;
		bindSweep();
		paintUnnamedChrome();
		paintSelection();
		modal.el.querySelector(".app-modal-box")?.focus?.({ preventScroll: true });
	}

	function paintSelection() {
		paintUndoHeader();
		if (!batch || !selection) return;
		const total = selection.order.length;
		const selectedCount = selection.selectedIds().length;
		const uncheckedCount = total - selectedCount;

		for (const wrapper of modal.body.querySelectorAll("[data-rv-fw]")) {
			const id = wrapper.dataset.rvFw;
			const on = sweep?.showing(id) ?? selection.has(id);
			wrapper.classList.toggle("sel", on);
			wrapper.querySelector("button[data-rv-face]")?.setAttribute("aria-pressed", String(on));
		}

		const selAll = modal.foot.querySelector("[data-rv-selectall]");
		if (selAll) {
			selAll.hidden = uncheckedCount === 0;
			selAll.textContent = `Select all ${fmt(total)}`;
		}
		const uncheckAll = modal.foot.querySelector("[data-rv-uncheckall]");
		if (uncheckAll) {
			uncheckAll.hidden = selectedCount === 0;
		}

		if (batch.kind === "named") {
			const first = batch.person.shortName || batch.person.name;
			const info = modal.foot.querySelector("[data-rv-finfo]");
			if (info) info.innerHTML = `<strong>${fmt(selectedCount)} of ${fmt(total)}</strong> selected`;
			const uncheckNote = modal.foot.querySelector("[data-rv-funcheck]");
			if (uncheckNote) {
				uncheckNote.textContent = selectedCount > 0 && uncheckedCount > 0
					? `${fmt(uncheckedCount)} unchecked ${uncheckedCount === 1 ? "face" : "faces"} will be marked Not ${first}`
					: "";
			}
			const confirmBtn = modal.foot.querySelector("[data-rv-confirm]");
			if (confirmBtn) {
				confirmBtn.disabled = busy || total === 0;
				confirmBtn.textContent = selectedCount > 0
					? `Confirm ${fmt(selectedCount)} as ${first}`
					: `Mark ${fmt(total)} as not ${first}`;
			}
			const otherRow = modal.foot.querySelector("[data-rv-other]");
			if (otherRow) {
				otherRow.hidden = total === 0;
				const targets = namedSecondaryTargets(selection);
				const scopeEl = otherRow.querySelector("[data-rv-scope]");
				if (scopeEl) scopeEl.textContent = total === 1 ? "On this face:" : targets.label;
				const notBtn = otherRow.querySelector("[data-rv-not]");
				if (notBtn) {
					notBtn.disabled = busy || total === 0;
					notBtn.setAttribute("aria-label", `Mark ${targets.ids.length} ${targets.scope === "unchecked" ? "unchecked" : "visible"} ${targets.ids.length === 1 ? "face" : "faces"} as not ${first}`);
				}
				const elseBtn = otherRow.querySelector("[data-rv-else]");
				if (elseBtn) {
					elseBtn.disabled = busy || total === 0;
					elseBtn.setAttribute("aria-expanded", String(namedElseOpen));
				}
				const ignBtn = otherRow.querySelector("[data-rv-named-ignore]");
				if (ignBtn) ignBtn.disabled = busy || total === 0;
				const nfBtn = otherRow.querySelector("[data-rv-named-notface]");
				if (nfBtn) nfBtn.disabled = busy || total === 0;
				const pop = modal.foot.querySelector("[data-rv-else-pop]");
				if (pop) {
					pop.hidden = !namedElseOpen || total === 0;
					const popTitle = pop.querySelector("[data-rv-else-title]");
					if (popTitle) {
						popTitle.textContent = `Move ${fmt(targets.ids.length)} ${targets.scope === "unchecked" ? "unchecked" : "visible"} ${targets.ids.length === 1 ? "face" : "faces"} to:`;
					}
					renderNamedElseCandidates();
				}
				namedElsePicker?.wait(busy);
			}
		} else if (batch.kind === "unnamed") {
			const info = modal.foot.querySelector("[data-rv-finfo]");
			if (info) info.innerHTML = `<strong>${fmt(selectedCount)} of ${fmt(total)}</strong> selected`;
			const nameBtn = modal.body.querySelector("[data-rv-namebtn]");
			if (nameBtn) {
				nameBtn.disabled = busy || selectedCount === 0;
				nameBtn.textContent = `Name ${fmt(selectedCount)} selected ${selectedCount === 1 ? "face" : "faces"}`;
			}
			const unkBtn = modal.foot.querySelector("[data-rv-unknown]");
			const apartBtn = modal.foot.querySelector("[data-rv-apart]");
			const notFaceBtn = modal.foot.querySelector("[data-rv-notface]");
			if (unkBtn) unkBtn.disabled = busy || selectedCount === 0;
			if (apartBtn) {
				apartBtn.hidden = total < 2;
				apartBtn.disabled = busy || selectedCount === 0 || uncheckedCount === 0;
			}
			if (notFaceBtn) notFaceBtn.disabled = busy || selectedCount === 0;
		}
		const skipBtn = modal.foot.querySelector("[data-rv-skip]");
		if (skipBtn) skipBtn.disabled = busy;
		paintUndoHeader();
	}

	async function runBusy(work) {
		if (busy) return;
		busy = true;
		paintSelection();
		try {
			await work();
		} catch (error) {
			env.say?.(`Not saved. ${error.message}`);
		} finally {
			busy = false;
			if (!closed) paintSelection();
		}
	}

	async function confirmNamed() {
		if (!batch || batch.kind !== "named" || !selection || selection.order.length === 0) return;
		const person = batch.person;
		const yesIds = selection.selectedIds();
		const noIds = selection.uncheckedIds();
		const bundle = people.newGroup();
		const batchKey = batch.batchKey;
		await runBusy(async () => {
			if (yesIds.length > 0) await people.assignFaces(yesIds, person.id, { group: bundle, surface: "face_review" });
			if (noIds.length > 0) await people.takeAwayFaces(noIds, person.id, { group: bundle, surface: "face_review" });
			changed = true;
			const label = yesIds.length > 0 ? `${person.name} (${fmt(yesIds.length)})` : `Not ${person.shortName || person.name} (${fmt(noIds.length)})`;
			undoStack.push({ group: bundle, label, batchKey });
			await loadNext();
		});
	}

	async function reassignSingle(faceId, targetPersonId) {
		if (!batch || batch.kind !== "named" || !selection || !faceId || !targetPersonId) return;
		const sourcePerson = batch.person;
		const targetName = index.get(targetPersonId)?.name
			?? batch.tiles.find((t) => t.faceId === faceId)?.looksLike?.name
			?? "them";
		const bundle = people.newGroup();
		const batchKey = batch.batchKey;
		await runBusy(async () => {
			await people.takeAwayFaces([faceId], sourcePerson.id, { toPersonId: targetPersonId, group: bundle, surface: "face_review" });
			changed = true;
			undoStack.push({ group: bundle, label: `${targetName} (1)`, batchKey });
			selection.remove(faceId);
			batch.tiles = batch.tiles.filter((tile) => tile.faceId !== faceId);
			[...modal.body.querySelectorAll("[data-rv-fw]")].find((el) => el.dataset.rvFw === faceId)?.remove();
			if (selection.order.length === 0) {
				await loadNext();
			} else {
				paintSelection();
			}
		});
	}

	async function actOnNamedTargets(kind, { choice = null } = {}) {
		if (!batch || batch.kind !== "named" || !selection || selection.order.length === 0) return;
		const person = batch.person;
		const first = person.shortName || person.name;
		const { ids } = namedSecondaryTargets(selection);
		if (ids.length === 0) return;
		const batchKey = batch.batchKey;
		const snapshot = structuredClone(batch);
		await runBusy(async () => {
			let undoEntry;
			if (kind === "not") {
				const bundle = people.newGroup();
				await people.takeAwayFaces(ids, person.id, { group: bundle, surface: "face_review" });
				undoEntry = { group: bundle, label: `Not ${first} (${fmt(ids.length)})`, batchKey, snapshot };
			} else if (kind === "move" && choice) {
				const bundle = people.newGroup();
				const targetName = choice.name
					?? index.get(choice.personId)?.name
					?? namedElseCands.find((c) => c.personId === choice.personId)?.name
					?? "them";
				const toPersonId = await chosenId(env, choice, { kind: person.kind === "animal" ? "animal" : "person", species: person.species ?? null }, bundle, "face_review");
				await people.takeAwayFaces(ids, person.id, { toPersonId, group: bundle, surface: "face_review" });
				index.load?.();
				undoEntry = { group: bundle, label: `${targetName} (${fmt(ids.length)})`, batchKey, snapshot };
			} else if (kind === "ignore") {
				const res = await people.markStranger(ids, "face_review");
				undoEntry = { changeSetId: res?.changeSetId ?? null, label: `ignore (${fmt(ids.length)})`, batchKey, snapshot };
			} else if (kind === "notface") {
				const res = await people.markNotFace(ids, "face_review");
				undoEntry = { changeSetId: res?.changeSetId ?? null, label: `not a face (${fmt(ids.length)})`, batchKey, snapshot };
			} else {
				return;
			}
			changed = true;
			undoStack.push(undoEntry);
			closeNamedElse();
			const actedSet = new Set(ids);
			for (const id of ids) selection.remove(id);
			batch.tiles = batch.tiles.filter((tile) => !actedSet.has(tile.faceId));
			for (const wrapper of modal.body.querySelectorAll("[data-rv-fw]")) {
				if (actedSet.has(wrapper.dataset.rvFw)) wrapper.remove();
			}
			if (selection.order.length === 0) {
				await loadNext();
			} else {
				paintSelection();
			}
		});
	}

	async function advanceAfterUnnamed(answeredIds, undoEntry, toastMessage) {
		const answeredSet = new Set(answeredIds);
		const remainingUnchecked = selection.order.filter((id) => !answeredSet.has(id));
		const nextAnchor = remainingUnchecked[0] ?? batch.group?.following ?? null;
		if (groupId) {
			if (nextAnchor) {
				activeGroupId = nextAnchor;
				await loadNext();
				return;
			}
			env.say?.(toastMessage, async () => {
				if (undoEntry.group) await people.undoGroup(undoEntry.group, "face_review");
				else if (undoEntry.changeSetId) await people.undo(undoEntry.changeSetId, "face_review");
				index.load?.();
				onClosed?.(true);
			}, FACE_UNDO);
			modal.close();
			return;
		}
		await loadNext();
	}

	async function nameUnnamed(choice) {
		if (!batch || batch.kind !== "unnamed" || !selection) return;
		const ids = selection.selectedIds();
		if (ids.length === 0) return;
		const animal = batch.group.kind === "animal";
		const bundle = people.newGroup();
		const batchKey = batch.batchKey;
		const snapshot = structuredClone(batch);
		const labelName = choice.name
			?? index.get(choice.personId)?.name
			?? batch.candidates?.find((c) => c.personId === choice.personId)?.name
			?? "person";
		await runBusy(async () => {
			const toPersonId = await chosenId(env, choice, { kind: animal ? "animal" : "person", species: batch.group.species }, bundle, "face_review");
			await people.assignFaces(ids, toPersonId, { group: bundle, surface: "face_review" });
			index.load?.();
			changed = true;
			const undoEntry = { group: bundle, label: `${labelName} (${fmt(ids.length)})`, batchKey, snapshot };
			undoStack.push(undoEntry);
			await advanceAfterUnnamed(ids, undoEntry, `${fmt(ids.length)} ${ids.length === 1 ? "face" : "faces"} named ${labelName}`);
		});
	}

	async function markUnnamed(kind) {
		if (!batch || batch.kind !== "unnamed" || !selection) return;
		const ids = selection.selectedIds();
		if (ids.length === 0) return;
		const batchKey = batch.batchKey;
		const snapshot = structuredClone(batch);
		await runBusy(async () => {
			const res = kind === "stranger"
				? await people.markStranger(ids, "face_review")
				: await people.markNotFace(ids, "face_review");
			changed = true;
			const undoEntry = {
				changeSetId: res?.changeSetId ?? null,
				label: kind === "stranger" ? `stranger (${fmt(ids.length)})` : `not a face (${fmt(ids.length)})`,
				batchKey,
				snapshot,
			};
			undoStack.push(undoEntry);
			const toastMsg = kind === "stranger"
				? `${fmt(ids.length)} ${ids.length === 1 ? "face" : "faces"} ignored. ${ids.length === 1 ? "It" : "They"} will not be suggested again.`
				: `${fmt(ids.length)} ${ids.length === 1 ? "face" : "faces"} marked as not a face`;
			await advanceAfterUnnamed(ids, undoEntry, toastMsg);
		});
	}

	async function keepApartUnnamed() {
		if (!batch || batch.kind !== "unnamed" || !selection) return;
		const selectedIds = selection.selectedIds();
		const selectedSet = new Set(selectedIds);
		const uncheckedIds = selection.order.filter((id) => !selectedSet.has(id));
		if (selectedIds.length === 0 || uncheckedIds.length === 0) return;
		const bundle = people.newGroup();
		const batchKey = batch.batchKey;
		const snapshot = structuredClone(batch);
		await runBusy(async () => {
			await people.keepApartFrom(uncheckedIds, selectedIds, bundle, "face_review");
			changed = true;
			const undoEntry = { group: bundle, label: `kept apart (${fmt(uncheckedIds.length)})`, batchKey, snapshot };
			undoStack.push(undoEntry);
			const splitSet = new Set(uncheckedIds);
			for (const id of uncheckedIds) selection.remove(id);
			batch.tiles = batch.tiles.filter((tile) => !splitSet.has(tile.faceId));
			for (const wrapper of modal.body.querySelectorAll("[data-rv-fw]")) {
				if (splitSet.has(wrapper.dataset.rvFw)) wrapper.remove();
			}
			if (batch.group) {
				const removed = uncheckedIds.length;
				if (typeof batch.group.tileCount === "number") batch.group.tileCount = Math.max(batch.tiles.length, batch.group.tileCount - removed);
				if (typeof batch.group.itemCount === "number") batch.group.itemCount = Math.max(batch.tiles.length, batch.group.itemCount - removed);
			}
			paintUnnamedChrome();
			paintSelection();
			modal.el.querySelector(".app-modal-box")?.focus?.({ preventScroll: true });
		});
	}

	async function skipBatch() {
		if (!batch || !batch.batchKey || busy) return;
		if (!skippedKeys.includes(batch.batchKey)) skippedKeys.push(batch.batchKey);
		await loadNext();
	}

	async function undoLast() {
		const entry = undoStack.pop();
		if (!entry) return;
		await runBusy(async () => {
			if (entry.group) await people.undoGroup(entry.group, "face_review");
			else if (entry.changeSetId) await people.undo(entry.changeSetId, "face_review");
			if (entry.batchKey) {
				const at = skippedKeys.indexOf(entry.batchKey);
				if (at >= 0) skippedKeys.splice(at, 1);
			}
			if (groupId) activeGroupId = groupId;
			changed = true;
			await loadNext();
			// Unnamed clusters re-form asynchronously after RegroupPause (1.5s); restore the snapshot immediately when empty.
			if (!closed && batch?.kind === "empty" && entry.snapshot) {
				batch = entry.snapshot;
				selection = createReviewSelection(batch.tiles);
				drawBatch();
			}
			index.load?.();
		});
	}

	function openTileFaceView(faceId) {
		if (!batch || !selection) return;
		const byId = new Map(batch.tiles.map((tile) => [tile.faceId, tile]));
		const tile = byId.get(faceId);
		if (!tile?.minnexItemId) return;
		const isNamed = batch.kind === "named";
		openFaceView({
			env,
			faceId,
			minnexItemId: tile.minnexItemId,
			ids: [...selection.order],
			itemOf: (id) => byId.get(id)?.minnexItemId,
			looksLikeOf: (id) => byId.get(id)?.looksLike ?? null,
			select: {
				has: (id) => selection.has(id),
				toggle: (id) => {
					selection.toggle(id, { range: false });
					paintSelection();
				},
			},
			onReassign: isNamed ? (id, targetId) => reassignSingle(id, targetId) : null,
			review: {
				personId: isNamed ? batch.person.id : null,
				personName: isNamed ? (batch.person.shortName || batch.person.name) : null,
				kind: isNamed ? (batch.person.kind ?? "person") : (batch.group?.kind ?? "person"),
				species: isNamed ? (batch.person.species ?? null) : (batch.group?.species ?? null),
				surface: "face_review",
				onDecided: async (decidedFaceId) => {
					changed = true;
					if (!selection || !batch) return;
					selection.remove(decidedFaceId);
					batch.tiles = batch.tiles.filter((entry) => entry.faceId !== decidedFaceId);
					[...modal.body.querySelectorAll("[data-rv-fw]")].find((node) => node.dataset.rvFw === decidedFaceId)?.remove();
					if (selection.order.length === 0) {
						if (groupId && !batch.group?.following) modal.close();
						else {
							if (groupId && batch.group?.following) activeGroupId = batch.group.following;
							await loadNext();
						}
					} else {
						paintSelection();
					}
				},
				onUndone: async () => {
					changed = true;
					if (groupId) activeGroupId = groupId;
					if (!closed) await loadNext();
				},
			},
			forPerson: isNamed ? batch.person.id : undefined,
		});
	}

	modal.el.addEventListener("mousedown", (event) => {
		if (event.target.closest("button[data-rv-face]")) event.preventDefault();
	});

	modal.el.addEventListener("click", (event) => {
		const btn = event.target.closest("button");
		if (!btn || btn.disabled) return;
		const d = btn.dataset;
		if ("rvUndo" in d) {
			undoLast();
		} else if (d.rvFace) {
			selection?.toggle(d.rvFace, { range: event.shiftKey });
			paintSelection();
		} else if (d.rvLook) {
			openTileFaceView(d.rvLook);
		} else if (d.rvMove) {
			const [faceId, targetId] = d.rvMove.split("|");
			reassignSingle(faceId, targetId);
		} else if ("rvSelectall" in d) {
			selection?.selectAll();
			paintSelection();
		} else if ("rvUncheckall" in d) {
			selection?.uncheckAll();
			paintSelection();
		} else if ("rvConfirm" in d) {
			confirmNamed();
		} else if ("rvNot" in d) {
			actOnNamedTargets("not");
		} else if ("rvElse" in d) {
			if (namedElseOpen) {
				closeNamedElse();
				paintSelection();
			} else {
				openNamedElse();
			}
		} else if ("rvElseClose" in d) {
			closeNamedElse();
			paintSelection();
			modal.foot.querySelector("[data-rv-else]")?.focus?.({ preventScroll: true });
		} else if (d.rvElsePerson) {
			actOnNamedTargets("move", { choice: { personId: d.rvElsePerson } });
		} else if ("rvNamedIgnore" in d) {
			actOnNamedTargets("ignore");
		} else if ("rvNamedNotface" in d) {
			actOnNamedTargets("notface");
		} else if (d.rvTogether) {
			const entry = togetherEntries.find((item) => item.personId === d.rvTogether);
			const itemIds = entry?.reason?.minnexItemIds ?? [];
			if (itemIds.length > 0) {
				if (env.context?.engine) {
					openPhotoFaces(env.context, itemIds[0], {
						allowNamed: true,
						sequence: itemIds,
						highlightPersonId: entry.personId,
						onChange: () => {
							changed = true;
						},
						onClosed: (didChange) => {
							if (didChange) {
								changed = true;
								if (!closed) loadNext();
							}
						},
					});
				} else {
					modal.close();
					env.context?.openPhoto?.(itemIds[0], { sequence: itemIds });
				}
			}
		} else if ("rvSkip" in d) {
			skipBatch();
		} else if ("rvReviewSkipped" in d) {
			skippedKeys.length = 0;
			loadNext();
		} else if ("rvRetry" in d) {
			loadNext();
		} else if (d.rvCand) {
			nameUnnamed({ personId: d.rvCand });
		} else if ("rvNamebtn" in d) {
			const input = modal.body.querySelector("[data-rv-picker] input");
			const typed = input?.value?.trim() ?? "";
			if (typed) {
				const animal = batch?.group?.kind === "animal";
				const existing = index.search?.(typed, { kind: animal ? "animal" : "person", species: batch?.group?.species ?? null })
					?.find((p) => p.name?.toLowerCase() === typed.toLowerCase());
				nameUnnamed(existing ? { personId: existing.id, name: existing.name } : { name: typed });
			} else if (batch?.candidates?.length) {
				nameUnnamed({ personId: batch.candidates[0].personId });
			} else {
				input?.focus();
			}
		} else if ("rvUnknown" in d) {
			markUnnamed("stranger");
		} else if ("rvApart" in d) {
			keepApartUnnamed();
		} else if ("rvNotface" in d) {
			markUnnamed("notface");
		}
	});

	const onEscapeCapture = (event) => {
		if (closed || busy || event.key !== "Escape" || !namedElseOpen) return;
		if (document.querySelector(".pp-fv")) return;
		const topModal = [...document.querySelectorAll(".app-modal")].at(-1);
		if (topModal && topModal !== modal.el) return;
		event.preventDefault();
		event.stopImmediatePropagation();
		closeNamedElse();
		paintSelection();
		modal.foot.querySelector("[data-rv-else]")?.focus?.({ preventScroll: true });
	};
	const onKey = (event) => {
		if (closed || busy) return;
		if (event.key === "Escape" && namedElseOpen) {
			event.preventDefault();
			event.stopImmediatePropagation();
			closeNamedElse();
			paintSelection();
			modal.foot.querySelector("[data-rv-else]")?.focus?.({ preventScroll: true });
			return;
		}
		const interactive = typeof event.target?.closest === "function"
			&& Boolean(event.target.closest('input, textarea, select, [contenteditable], button, a[href], [role="button"]'));
		if (event.key === "Enter" && !interactive && !namedElseOpen && batch?.kind === "named" && !document.querySelector(".pp-fv")) {
			event.preventDefault();
			confirmNamed();
		}
	};
	globalThis.addEventListener?.("keydown", onEscapeCapture, true);
	document.addEventListener("keydown", onKey);

	loadNext();
	return {
		el: modal.el,
		close: modal.close,
		/** Exposed for tests to await initial or subsequent batch load cleanly. */
		reload: loadNext,
	};
}
