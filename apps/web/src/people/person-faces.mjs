// A person's (or pet's) Faces tab: at most three clear sections.
// 1. Suggested for <Name>: one viewport-fitted batch of unassigned faces, all preselected by default so the user can
//    uncheck exceptions or click a runner-up suggestion, then confirm the batch in one undoable click.
// 2. Worth checking: one viewport-fitted batch of assigned faces with low similarity or closer to someone else, sorted
//    most-likely-wrong first and starting unchecked so likely mistakes are never pre-confirmed; supports one-click inline
//    <Other>?, Keep, and Not <Name> pills plus explicit multi-select bulk Confirm / Not <Name> actions.
// 3. <Name>'s faces: unified settled grid (confirmed, automatic, and from file) with source filter pills, portrait
//    star, face size control, and multi-select footer reassignment.
import { esc, fmt } from "../ui/format.mjs";
import { PAGE_MOST, readAll } from "../engine/people.mjs";
import { createAlike } from "./alike.mjs";
import { createFaceGrid } from "./face-grid.mjs";
import { TILE_PIXELS } from "./faces.mjs";
import {
	BANDS,
	FACE_COL_BUCKETS,
	FACE_UNDO,
	SETTLED,
	SETTLED_FILTERS,
	SUGGESTED,
	WORTH_CHECKING,
	batchSecondaryTargets,
	batchSizeForWidth,
	clampFaceCols,
	copiesOf,
	countSettledBySource,
	createFaceBatchState,
	faceAgeBadge,
	faceColBucket,
	faceTitle,
	filterSettledTiles,
	matchScore,
	matchWidth,
	mergeSettledBands,
	readFaceCols,
	scoreTitle,
	writeFaceCols,
} from "./faces-model.mjs";
import { destroyHorizontalScrolls, syncHorizontalScroll } from "./hscroll.mjs";
import { openFaceView } from "./face-view.mjs";
import { lookAt } from "./look.mjs";
import { chooseFaces, monthYearText, reasonsText } from "./model.mjs";
import { candidatePillsHtml, chosenId, mountPicker, mountReassignPicker } from "./picker.mjs";
import { openReviewFacesModal } from "./review-faces-modal.mjs";
import { enableSweep } from "./sweep.mjs";

/** How many tiles are drawn at a time, a frame apart, so thousands of faces never hold the page for long. */
const CHUNK = 240;
/** How long an answer is saved before a line says what is being saved and for how long. */
const SAVING_LINE_MS = 500;
/** How many of the faces most in doubt say who else they could be. */
const CANDIDATE_FACES = 300;
const SUGGESTED_PAGE_SIZE = 200;

const LOOK_ICON = '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" aria-hidden="true"><circle cx="7" cy="7" r="4.5"/><path d="M10.5 10.5 14 14"/></svg>';

/**
 * @param {object} shared  what the tabs of a person's page share (see person-page.mjs)
 */
export function createFacesTab(shared) {
	const { env } = shared;
	const { people, index, pictures } = env;
	const el = document.createElement("div");
	el.className = "pp-tab pp-facestab";
	let loaded = false;
	let active = false;
	/** Per section: { suggested, look, settled }. Each holds { tiles, total }. */
	let lists = { suggested: { tiles: [], total: 0, hasMore: false }, look: { tiles: [], total: 0 }, settled: { tiles: [], total: 0 } };
	let loadingMoreSuggested = false;
	/** Active source filter for the settled section. */
	let settledFilter = "all";
	/** Batch paging and selection state: Suggested preselects every visible tile by default (FR-23-028); Worth checking starts unchecked. */
	const suggestedBatch = createFaceBatchState(batchSizeForWidth(0));
	const lookBatch = createFaceBatchState(batchSizeForWidth(0), { shouldPreselect: () => false });
	/** Who the faces in doubt could be instead, worked out when the faces are read. */
	let candidates = [];
	/** Counts the asks for who the faces could be, so an answer that comes late is not shown over a newer one. */
	let candidateAsks = 0;
	let grid = null;
	let suggestedSweep = null;
	let lookSweep = null;
	let alikeWatch = null;
	let resizeObserver = null;
	let activeBucket = "wide";
	let faceCols = FACE_COL_BUCKETS.wide.defaultCols;
	let working = false;
	/** Counts the reads and the drawings, so an answer that comes late is not drawn over newer ones. */
	let reads = 0;
	let drawings = 0;
	/** Whether the tab is still reading or drawing its faces. */
	let settling = false;
	/** The person's count of faces that may be them when that section was last read. */
	let suggestedFor = 0;
	/** Whether suggestions are being read again, and whether to read once calm. */
	let suggestReading = false;
	let suggestWanted = false;
	/** The answer being saved: the button pressed, what it and the line say meanwhile, and since when. */
	let saving = null;
	/** The field that says who the chosen faces are instead. */
	let other = null;
	/** Inline "Someone else…" popover state for the Suggested batch bar. */
	let suggestedElseOpen = false;
	let suggestedElsePicker = null;
	let suggestedElseCands = [];
	/** The likeness values of the set the faces are in, as the last faces read gave them. */
	let limits = {};

	const animal = () => shared.kind === "animal";
	const first = () => shared.first();
	const suggestedCount = () => shared.person?.faceCounts?.suggestedFaces ?? 0;
	const openSuggested = () => lists.suggested.tiles.filter((tile) => !tile.done);
	const suggestedOpenTotal = () => {
		const open = openSuggested().length;
		const done = lists.suggested.tiles.length - open;
		return Math.max(open, (lists.suggested.total ?? open) - done);
	};
	const openLook = () => lists.look.tiles.filter((tile) => !tile.done);
	const openSettled = () => lists.settled.tiles.filter((tile) => !tile.done);

	const measureBatchSize = () => {
		const width = el.clientWidth || (typeof globalThis.innerWidth === "number" ? globalThis.innerWidth : 0);
		return batchSizeForWidth(width);
	};

	const currentModalityBucket = () => {
		const vw = typeof globalThis.innerWidth === "number" && globalThis.innerWidth > 0 ? globalThis.innerWidth : 0;
		const bodyClasses = globalThis.document?.body?.classList;
		if (bodyClasses?.contains?.("mobile") && !bodyClasses?.contains?.("mobile-landscape")) return "mobile";
		if (bodyClasses?.contains?.("narrow")) return "narrow";
		return faceColBucket(vw || el.clientWidth || 1280);
	};

	function applyFaceCols(nextCols = null, { persist = false } = {}) {
		const bucket = currentModalityBucket();
		activeBucket = bucket;
		const spec = FACE_COL_BUCKETS[bucket] ?? FACE_COL_BUCKETS.wide;
		const resolved = nextCols === null
			? readFaceCols(bucket)
			: persist
				? writeFaceCols(bucket, nextCols)
				: clampFaceCols(nextCols, bucket);
		faceCols = resolved;
		el.style.setProperty("--face-cols", String(faceCols));
		el.dataset.faceBucket = bucket;
		el.dataset.faceCols = String(faceCols);
		for (const label of el.querySelectorAll("[data-face-cols-label]")) {
			label.textContent = `${faceCols}/row`;
		}
		for (const btn of el.querySelectorAll('[data-face-cols-step="-1"]')) {
			btn.disabled = faceCols <= spec.min;
		}
		for (const btn of el.querySelectorAll('[data-face-cols-step="1"]')) {
			btn.disabled = faceCols >= spec.max;
		}
	}

	const onWindowResize = () => {
		if (!loaded || !active) return;
		const nextBucket = currentModalityBucket();
		if (nextBucket !== activeBucket) applyFaceCols(null, { persist: false });
	};

	const visibleSuggested = () => suggestedBatch.visible(openSuggested());
	const visibleLook = () => lookBatch.visible(openLook());

	const bandCaption = (tile) => {
		if (typeof tile.likeness !== "number") return tile.by === "user" ? '<em class="pp-said" title="Confirmed by you">✓</em>' : "";
		const mark = tile.by === "user"
			? '<em class="pp-said" title="Confirmed by you">✓</em>'
			: tile.by === "auto"
				? '<em class="pp-said pp-auto" title="Named automatically">✦</em>'
				: tile.by === "metadata"
					? `<em class="pp-said" title="Named in ${esc(tile.namedFrom ?? "the photo file")}">✓</em>`
					: "";
		return `<span class="pp-fitrow"><span class="pp-fitbar" aria-hidden="true"><b style="width:${matchWidth(tile.likeness)}%"></b></span><span class="pp-score" title="${esc(scoreTitle(first(), animal() ? "animal" : "person"))}">${matchScore(tile.likeness)}</span>${mark}</span>`;
	};

	/** A face assigned to this person or pet (either in Worth checking or settled). */
	function toAssignedTile(raw, section) {
		const otherPerson = raw.looksLike && index.get(raw.looksLike.personId);
		const tile = {
			faceId: raw.faceId,
			minnexItemId: raw.minnexItemId,
			twins: raw.twins,
			likeness: raw.likeness,
			by: raw.by,
			namedFrom: raw.namedFrom,
			band: raw.band,
			section,
			looksLike: raw.looksLike ?? null,
			ageCheck: raw.ageCheck ?? null,
			age: raw.age ?? raw.attributes?.age ?? null,
			isPortrait: raw.isPortrait,
			done: null,
			raw,
		};
		if ("capturedAt" in raw) tile.capturedAt = raw.capturedAt;
		tile.ageBadge = section === WORTH_CHECKING.key && !animal() ? faceAgeBadge(tile, shared.person) : null;
		tile.title = faceTitle(raw, { first: first(), otherName: otherPerson?.name, person: animal() ? null : shared.person, ...limits });
		tile.caption = bandCaption(tile);
		const name = first();
		const portrait = `<button type="button" class="pp-cover ${raw.isPortrait ? "on" : ""}" data-cover="${esc(raw.faceId)}" aria-label="Use as the portrait" aria-pressed="${Boolean(raw.isPortrait)}" title="Use as the portrait">★</button>`;
		if (section === WORTH_CHECKING.key) {
			const primary = otherPerson
				? `<button type="button" class="pp-more" data-move="${esc(raw.faceId)}|${esc(otherPerson.id)}" title="Looks more like ${esc(otherPerson.name)}: move it there">${esc(otherPerson.shortName || otherPerson.name)}?</button>`
				: `<button type="button" class="pp-tile-btn" data-keep="${esc(raw.faceId)}" title="Keep as ${esc(name)}">Keep</button>`;
			const remove = `<button type="button" class="pp-tile-btn" data-not-one="${esc(raw.faceId)}" title="Remove from ${esc(name)}">Not ${esc(name)}</button>`;
			tile.extra = `<span class="pp-tile-acts">${primary}${remove}</span>${portrait}`;
		} else {
			tile.extra = portrait;
		}
		return tile;
	}

	/** An unassigned face suggested for this person or pet. */
	function toSuggestedTile(raw) {
		const otherPerson = raw.looksLike && index.get(raw.looksLike.personId);
		const likeness = typeof raw.likeness === "number" ? raw.likeness : null;
		const tile = {
			faceId: raw.faceId,
			minnexItemId: raw.minnexItemId,
			twins: raw.twins,
			likeness,
			highConfidence: raw.highConfidence !== false,
			looksLike: raw.looksLike ?? null,
			...("capturedAt" in raw ? { capturedAt: raw.capturedAt } : {}),
			done: null,
			raw,
		};
		tile.title = typeof likeness === "number" ? faceTitle({ likeness }, { first: first(), otherName: otherPerson?.name, ...limits }) : "";
		tile.caption = typeof likeness === "number" ? bandCaption({ likeness, by: null }) : "";
		return tile;
	}

	function suggestedTileHtml(tile, number) {
		const copies = (tile.twins?.length ?? 0) + 1;
		const selected = suggestedBatch.has(tile.faceId);
		const date = "capturedAt" in tile ? `<span class="pp-fdate">${esc(monthYearText(tile.capturedAt))}</span>` : "";
		const look = tile.minnexItemId
			? `<button type="button" class="pp-look" data-slook="${esc(tile.faceId)}" aria-label="View in photo" title="View in photo">${LOOK_ICON}</button>`
			: "";
		const otherPerson = tile.looksLike && index.get(tile.looksLike.personId);
		const runnerUp = otherPerson
			? `<span class="pp-tile-acts"><button type="button" class="pp-more" data-smove="${esc(tile.faceId)}|${esc(otherPerson.id)}" title="Looks like ${esc(otherPerson.name)}: assign there">${esc(otherPerson.shortName || otherPerson.name)}?</button></span>`
			: "";
		return `<span class="pp-fw${selected ? " sel" : ""}" data-sfw="${esc(tile.faceId)}">`
			+ `<button type="button" class="pp-face" data-sface="${esc(tile.faceId)}" aria-pressed="${selected}" aria-label="${esc(number ? `Suggested face ${number}` : "Suggested face")}${copies > 1 ? `, ${copies} copies` : ""}">`
			+ `<i${tile.title ? ` title="${esc(tile.title)}"` : ""}>${pictures.faceImage(tile.faceId, shared.id, TILE_PIXELS)}</i>${date}`
			+ `${tile.caption ? `<span class="pp-fc">${tile.caption}</span>` : ""}`
			+ `${copies > 1 ? `<em class="pp-twins" title="${copies} copies, versions or burst frames of this photo">×${copies}</em>` : ""}`
			+ `<span class="pp-fd"></span></button>${look}${runnerUp}</span>`;
	}

	function lookTileHtml(tile, number) {
		const copies = (tile.twins?.length ?? 0) + 1;
		const selected = lookBatch.has(tile.faceId);
		const date = "capturedAt" in tile ? `<span class="pp-fdate">${esc(monthYearText(tile.capturedAt))}</span>` : "";
		const ageBadge = tile.ageBadge
			? `<span class="pp-age-badge" data-testid="look-age-badge" title="${esc(tile.ageBadge.tooltip)}">${esc(tile.ageBadge.label)}</span>`
			: "";
		const look = tile.minnexItemId
			? `<button type="button" class="pp-look" data-llook="${esc(tile.faceId)}" aria-label="View in photo" title="View in photo">${LOOK_ICON}</button>`
			: "";
		return `<span class="pp-fw${selected ? " sel" : ""}" data-fw="${esc(tile.faceId)}" data-lfw="${esc(tile.faceId)}">`
			+ `<button type="button" class="pp-face" data-lface="${esc(tile.faceId)}" aria-pressed="${selected}" aria-label="${esc(number ? `Worth checking face ${number}` : "Worth checking face")}${copies > 1 ? `, ${copies} copies` : ""}">`
			+ `<i${tile.title ? ` title="${esc(tile.title)}"` : ""}>${pictures.faceImage(tile.faceId, shared.id, TILE_PIXELS)}</i>${date}`
			+ `${tile.caption ? `<span class="pp-fc">${tile.caption}</span>` : ""}`
			+ ageBadge
			+ `${copies > 1 ? `<em class="pp-twins" title="${copies} copies, versions or burst frames of this photo">×${copies}</em>` : ""}`
			+ `<span class="pp-fd"></span></button>${look}${tile.extra ?? ""}</span>`;
	}

	/** Keeps the likeness values a faces read gives for its set (`sure`, `lookAgain`). */
	function keepLimits(answer) {
		if (typeof answer?.sure === "number" || typeof answer?.lookAgain === "number") {
			limits = { sure: answer.sure, lookAgain: answer.lookAgain };
		}
	}

	async function fetchPage(band, offset, limit) {
		const answer = await people.faces(shared.id, { band, offset, limit });
		keepLimits(answer);
		const section = band === WORTH_CHECKING.key ? WORTH_CHECKING.key : SETTLED.key;
		return { tiles: answer.tiles.map((raw) => toAssignedTile(raw, section)), total: answer.page.total };
	}

	/** Reads every band, keeping `look` for Worth checking and merging `sure`, `auto`, and `maybe` into settled. */
	async function fetchAssigned() {
		const answer = await people.facesByBand(shared.id, Object.fromEntries(BANDS.map(({ key }) => [key, PAGE_MOST])));
		keepLimits(answer);
		const fetched = await Promise.all(BANDS.map(({ key }) => {
			const list = answer.lists?.[key];
			const section = key === WORTH_CHECKING.key ? WORTH_CHECKING.key : SETTLED.key;
			return readAll((offset, limit) => fetchPage(key, offset, limit), {
				first: { tiles: (list?.tiles ?? []).map((raw) => toAssignedTile(raw, section)), total: list?.total ?? 0 },
			});
		}));
		const byBand = Object.fromEntries(BANDS.map(({ key }, at) => [key, fetched[at]]));
		const settledTiles = mergeSettledBands(byBand);
		return {
			look: byBand.look,
			settled: { tiles: settledTiles, total: settledTiles.length },
		};
	}

	async function fetchSuggested(offset = 0) {
		const arg = offset > 0
			? { surface: `person-suggestions:${shared.id}`, offset, limit: SUGGESTED_PAGE_SIZE }
			: `person-suggestions:${shared.id}`;
		const answer = await people.suggestions(shared.id, arg);
		const tiles = (answer.tiles ?? []).map(toSuggestedTile);
		const total = Math.max(tiles.length, answer.page?.total ?? answer.tileCount ?? tiles.length);
		return { tiles, total, hasMore: tiles.length > 0 && offset + tiles.length < total };
	}

	async function load() {
		const mine = ++reads;
		const count = suggestedCount();
		settling = true;
		drawings += 1;
		el.innerHTML = '<p class="pp-wait">Loading faces…</p>';
		let found;
		try {
			found = await Promise.all([
				people.status().then((status) => status.loaded === false, () => false),
				fetchSuggested(),
				fetchAssigned(),
			]);
		} catch (error) {
			if (mine !== reads) return;
			settling = false;
			if (error?.name !== "AbortError") el.innerHTML = `<p class="pp-wait">${esc(error.message)}</p>`;
			return;
		}
		if (mine !== reads) return;
		const [busy, suggested, assigned] = found;
		working = busy;
		lists = { suggested, look: assigned.look, settled: assigned.settled };
		suggestedFor = count;
		const nextSize = measureBatchSize();
		suggestedBatch.reset(openSuggested(), nextSize);
		lookBatch.reset(openLook(), nextSize);
		candidates = [];
		loaded = true;
		draw();
		findCandidates(mine);
	}

	/** Refreshes both suggestions and assigned sections live after a batch confirmation or undo. */
	async function refreshAll() {
		const mine = ++reads;
		const count = suggestedCount();
		try {
			const [suggested, assigned] = await Promise.all([fetchSuggested(), fetchAssigned()]);
			if (mine !== reads) return;
			lists = { suggested, look: assigned.look, settled: assigned.settled };
			suggestedFor = count;
			const nextSize = measureBatchSize();
			suggestedBatch.reset(openSuggested(), nextSize);
			lookBatch.reset(openLook(), nextSize);
			draw();
			findCandidates(mine);
		} catch {
			// Keep current DOM if refresh fails.
		}
	}

	function findCandidates(mine, joined = []) {
		const ids = [...new Set([...joined, ...lists.suggested.tiles, ...lists.look.tiles].map((tile) => tile.faceId))].slice(0, CANDIDATE_FACES);
		if (ids.length === 0) return;
		const asked = ++candidateAsks;
		people.candidates(ids, { aboutPersonId: shared.id, excludedPersonIds: [shared.id] }).then((result) => {
			if (mine !== reads || asked !== candidateAsks) return;
			candidates = result.candidates ?? [];
			const host = el.querySelector("[data-cands]");
			if (host) host.innerHTML = candidatesHtml();
		}).catch(() => {});
	}

	function candidatesHtml() {
		const names = index.firstNames();
		return candidates.map((candidate) => `<button type="button" class="pp-cand" data-person="${esc(candidate.personId)}">${pictures.avatar(index.get(candidate.personId) ?? { name: candidate.name }, 1.5)}<span><b>${esc(candidate.name ?? "")}</b><small>${esc(reasonsText(candidate, names))}</small></span></button>`).join("");
	}

	const densityStepperHtml = () => {
		const spec = FACE_COL_BUCKETS[activeBucket] ?? FACE_COL_BUCKETS.wide;
		return `<span class="pp-face-zoom" role="group" aria-label="Faces per row" data-testid="person-faces-density">`
			+ `<button type="button" class="pp-fz-btn" data-face-cols-step="-1" data-testid="person-faces-zoom-in" aria-label="Fewer faces per row (larger faces)" title="Larger faces (fewer per row)"${faceCols <= spec.min ? " disabled" : ""}>−</button>`
			+ `<span class="pp-fz-val" data-face-cols-label data-testid="person-faces-cols-label" aria-live="polite">${faceCols}/row</span>`
			+ `<button type="button" class="pp-fz-btn" data-face-cols-step="1" data-testid="person-faces-zoom-out" aria-label="More faces per row (smaller faces)" title="Smaller faces (more per row)"${faceCols >= spec.max ? " disabled" : ""}>+</button>`
			+ "</span>";
	};

	const SUGGESTED_BAR_ATTRS = {
		wrapperAttr: "data-sfw",
		faceAttr: "data-sface",
		infoAttr: "data-batch-info",
		uncheckAttr: "data-batch-uncheck-note",
		selectAllAttr: "data-batch-selectall",
		uncheckAllAttr: "data-batch-uncheckall",
		nextAttr: "data-nextbatch",
		confirmAttr: "data-confirm-batch",
	};

	const LOOK_BAR_ATTRS = {
		wrapperAttr: "data-lfw",
		faceAttr: "data-lface",
		infoAttr: "data-look-batch-info",
		uncheckAttr: "data-look-uncheck-note",
		selectAllAttr: "data-look-selectall",
		uncheckAllAttr: "data-look-uncheckall",
		nextAttr: "data-look-nextbatch",
		confirmAttr: "data-look-confirm-batch",
		notBatchAttr: "data-look-not-batch",
		explicitSelection: true,
	};

	function closeSuggestedElse() {
		suggestedElseOpen = false;
		suggestedElseCands = [];
		suggestedElsePicker?.destroy();
		suggestedElsePicker = null;
	}

	function renderSuggestedElseCandidates(section) {
		const host = section?.querySelector("[data-batch-cands]");
		if (!host) return;
		host.innerHTML = candidatePillsHtml(suggestedElseCands, { index, pictures, dataAttr: "data-batch-person" });
	}

	function openSuggestedElse() {
		const batch = visibleSuggested();
		if (batch.length === 0 || saving) return;
		const targets = batchSecondaryTargets(batch, (id) => suggestedBatch.has(id));
		suggestedElseOpen = true;
		suggestedElseCands = [];
		paintSuggestedBar();
		const section = el.querySelector('[data-part="suggested"]');
		const pickerHost = section?.querySelector("[data-batch-else-picker]");
		if (pickerHost) {
			const currentReads = reads;
			suggestedElsePicker?.destroy();
			suggestedElsePicker = mountReassignPicker({
				host: pickerHost,
				index,
				pictures,
				people,
				targetFaceIds: targets.ids,
				aboutPersonId: shared.id,
				excludeIds: [shared.id],
				kind: animal() ? "animal" : "person",
				species: animal() ? shared.person?.species ?? null : null,
				onChoose: (choice) => actOnSuggestedTargets("move", { choice }),
				onCandidates: (list) => {
					if (currentReads !== reads || !suggestedElseOpen) return;
					suggestedElseCands = list;
					renderSuggestedElseCandidates(el.querySelector('[data-part="suggested"]'));
				},
			});
		}
	}

	function paintBatchBar(section, batchState, openTiles, attrs, sweep = null, totalOpen = openTiles.length) {
		if (!section || section.hidden) return;
		const batch = batchState.visible(openTiles);
		const selectedCount = batch.filter((tile) => batchState.has(tile.faceId)).length;
		const uncheckedCount = batch.length - selectedCount;
		const effectiveTotal = Math.max(openTiles.length, totalOpen);
		const remaining = Math.max(0, effectiveTotal - batch.length);
		const name = first();

		for (const wrapper of section.querySelectorAll(`[${attrs.wrapperAttr}]`)) {
			const id = wrapper.getAttribute(attrs.wrapperAttr);
			const on = sweep?.showing(id) ?? batchState.has(id);
			wrapper.classList.toggle("sel", on);
			wrapper.querySelector(`button[${attrs.faceAttr}]`)?.setAttribute("aria-pressed", String(on));
		}

		const info = section.querySelector(`[${attrs.infoAttr}]`);
		if (info) {
			const rest = remaining > 0 ? `, ${fmt(remaining)} more in next batch` : "";
			info.innerHTML = `<strong>${fmt(selectedCount)} of ${fmt(batch.length)}</strong> selected${rest}`;
		}
		const selAllBtn = section.querySelector(`[${attrs.selectAllAttr}]`);
		if (selAllBtn) selAllBtn.hidden = batch.length === 0 || selectedCount === batch.length;
		const uncheckAllBtn = section.querySelector(`[${attrs.uncheckAllAttr}]`);
		if (uncheckAllBtn) uncheckAllBtn.hidden = batch.length === 0 || selectedCount === 0;
		const uncheckNote = section.querySelector(`[${attrs.uncheckAttr}]`);
		if (uncheckNote) {
			uncheckNote.textContent = !attrs.explicitSelection && selectedCount > 0 && uncheckedCount > 0
				? `${fmt(uncheckedCount)} unchecked will be marked Not ${name}`
				: "";
		}
		const nextBtn = section.querySelector(`[${attrs.nextAttr}]`);
		if (nextBtn) {
			nextBtn.hidden = remaining === 0;
			if (remaining > 0) {
				const nextOffset = batchState.offset + batchState.size >= effectiveTotal ? 0 : batchState.offset + batchState.size;
				const nextCount = Math.min(batchState.size, effectiveTotal - nextOffset);
				nextBtn.textContent = `Show next ${fmt(nextCount)}`;
			}
		}
		const confirmBtn = section.querySelector(`[${attrs.confirmAttr}]`);
		if (confirmBtn && !saving) {
			if (attrs.explicitSelection) {
				confirmBtn.disabled = selectedCount === 0;
				confirmBtn.textContent = selectedCount > 0
					? `Confirm ${fmt(selectedCount)} as ${name}`
					: `Confirm as ${name}`;
			} else {
				confirmBtn.disabled = batch.length === 0;
				confirmBtn.textContent = selectedCount > 0
					? `Confirm ${fmt(selectedCount)} as ${name}`
					: `Mark ${fmt(batch.length)} as not ${name}`;
			}
		}
		if (attrs.notBatchAttr) {
			const notBatchBtn = section.querySelector(`[${attrs.notBatchAttr}]`);
			if (notBatchBtn && !saving) {
				notBatchBtn.disabled = selectedCount === 0;
				notBatchBtn.textContent = selectedCount > 0
					? `Mark ${fmt(selectedCount)} not ${name}`
					: `Not ${name}`;
			}
		}

		const otherRow = section.querySelector("[data-sbar-other]");
		if (otherRow) {
			otherRow.hidden = batch.length === 0;
			const targets = batchSecondaryTargets(batch, (id) => batchState.has(id));
			const scopeEl = otherRow.querySelector("[data-sbar-scope]");
			if (scopeEl) scopeEl.textContent = targets.label;
			const notBtn = otherRow.querySelector("[data-batch-not]");
			if (notBtn && !saving) {
				notBtn.disabled = batch.length === 0;
				notBtn.textContent = `Not ${name}`;
				notBtn.setAttribute("aria-label", `Mark ${targets.ids.length} ${targets.scope === "unchecked" ? "unchecked" : "visible"} ${targets.ids.length === 1 ? "face" : "faces"} as not ${name}`);
			}
			const elseBtn = otherRow.querySelector("[data-batch-else]");
			if (elseBtn) {
				elseBtn.disabled = batch.length === 0 || Boolean(saving);
				elseBtn.setAttribute("aria-expanded", String(suggestedElseOpen));
			}
			const ignoreBtn = otherRow.querySelector("[data-batch-ignore]");
			if (ignoreBtn && !saving) ignoreBtn.disabled = batch.length === 0;
			const notFaceBtn = otherRow.querySelector("[data-batch-notface]");
			if (notFaceBtn && !saving) notFaceBtn.disabled = batch.length === 0;
			const pop = section.querySelector("[data-batch-else-pop]");
			if (pop) {
				pop.hidden = !suggestedElseOpen || batch.length === 0;
				const popTitle = pop.querySelector("[data-batch-else-title]");
				if (popTitle) {
					popTitle.textContent = `Move ${fmt(targets.ids.length)} ${targets.scope === "unchecked" ? "unchecked" : "visible"} ${targets.ids.length === 1 ? "face" : "faces"} to:`;
				}
				renderSuggestedElseCandidates(section);
			}
		}
	}

	function paintSuggestedBar() {
		paintBatchBar(el.querySelector('[data-part="suggested"]'), suggestedBatch, openSuggested(), SUGGESTED_BAR_ATTRS, suggestedSweep, suggestedOpenTotal());
	}

	function paintLookBar() {
		paintBatchBar(el.querySelector('[data-part="look"]'), lookBatch, openLook(), LOOK_BAR_ATTRS, lookSweep);
	}

	function paintSuggestedSection() {
		const section = el.querySelector('[data-part="suggested"]');
		if (!section) return;
		const open = openSuggested();
		section.hidden = open.length === 0;
		if (open.length === 0) {
			suggestedBatch.selected.clear();
			const gridEl = section.querySelector('[data-band="suggested"]');
			if (gridEl) gridEl.innerHTML = "";
			return;
		}
		const batch = visibleSuggested();
		suggestedBatch.pruneToVisible(batch);
		const totalOpen = suggestedOpenTotal();
		const meta = section.querySelector("[data-suggested-meta]");
		if (meta) {
			meta.textContent = batch.length < totalOpen
				? `Showing strongest ${fmt(batch.length)} of ${fmt(totalOpen)} unassigned faces`
				: `${fmt(totalOpen)} unassigned ${totalOpen === 1 ? "face" : "faces"}`;
		}
		const gridEl = section.querySelector('[data-band="suggested"]');
		if (gridEl) {
			gridEl.innerHTML = batch.map((tile, idx) => suggestedTileHtml(tile, idx + 1)).join("");
		}
		paintSuggestedBar();
	}

	function paintLookSection() {
		const section = el.querySelector('[data-part="look"]');
		if (!section) return;
		const open = openLook();
		section.hidden = open.length === 0;
		if (open.length === 0) {
			lookBatch.selected.clear();
			const gridEl = section.querySelector('[data-band="look"]');
			if (gridEl) gridEl.innerHTML = "";
			return;
		}
		const batch = visibleLook();
		lookBatch.pruneToVisible(batch);
		const countEl = section.querySelector("[data-look-total]");
		if (countEl) {
			countEl.textContent = batch.length < open.length
				? `Showing ${fmt(batch.length)} of ${fmt(open.length)} faces`
				: `${fmt(open.length)} ${open.length === 1 ? "face" : "faces"}`;
		}
		const gridEl = section.querySelector('[data-band="look"]');
		if (gridEl) {
			gridEl.innerHTML = batch.map((tile, idx) => lookTileHtml(tile, idx + 1)).join("");
		}
		paintLookBar();
	}

	function paintSettledGrid() {
		const host = el.querySelector('[data-band="settled"]');
		if (!host || !grid) return;
		const matching = filterSettledTiles(lists.settled.tiles, settledFilter);
		const visibleIds = new Set(matching.map((tile) => tile.faceId));
		const hiddenChosen = [...grid.chosen].filter((id) => {
			const tile = grid.tile(id);
			return tile?.section === SETTLED.key && !visibleIds.has(id);
		});
		if (hiddenChosen.length > 0) grid.set(hiddenChosen, false);
		host.innerHTML = matching.map((tile) => grid.tileHtml(tile)).join("");
		const empty = el.querySelector("[data-filter-empty]");
		if (empty) empty.hidden = matching.length > 0 || openSettled().length === 0;
		grid.paint();
	}

	function draw() {
		alikeWatch?.stop();
		closeSuggestedElse();
		suggestedSweep?.stop();
		suggestedSweep = null;
		lookSweep?.stop();
		lookSweep = null;
		grid?.destroy();
		grid = createFaceGrid({
			pictures,
			forPerson: shared.id,
			onChange: paint,
			onAlike: paintAlike,
			onLook: (faceId) => lookAt({
				env,
				grid,
				faceId,
				forPerson: shared.id,
				onReassign: (id, personId) => move({ personId }, [id]),
			}),
		});
		alikeWatch = createAlike({ people, grid, isClosed: () => !loaded });
		const name = first();
		const hasAny = openSuggested().length > 0 || openLook().length > 0 || openSettled().length > 0;
		if (!hasAny) {
			settling = false;
			el.innerHTML = `<p class="pp-empty">No faces are named ${esc(name)} yet.</p>`;
			return;
		}
		const filterPills = SETTLED_FILTERS.map(({ key, label }) =>
			`<button type="button" class="pp-sfilter${settledFilter === key ? " on" : ""}" data-sfilter="${key}" aria-pressed="${settledFilter === key}">${esc(label)} <span data-sfcount="${key}">0</span></button>`,
		).join("");

		const workingHtml = working ? '<p class="pp-wait">Comparing face similarity…</p>' : "";
		applyFaceCols(null, { persist: false });
		el.innerHTML = [
			workingHtml,
			`<div class="pp-ftop" data-top-size><span class="pp-note" data-top-named></span>${densityStepperHtml()}</div>`,
			"<div data-suggested-host>",
			'<section class="pp-fband pp-fband-suggested" data-part="suggested" hidden>',
			`<div class="pp-fbh"><div class="pp-fbtitle"><h3>${esc(SUGGESTED.title(name))}</h3><span class="pp-count" data-suggested-meta></span></div><button type="button" class="btn tiny" data-quick-review>Quick review ${esc(name)}</button></div>`,
			`<p class="pp-fbnote">${esc(SUGGESTED.note(name))}</p>`,
			'<div class="pp-faces pp-bigfaces" data-band="suggested"></div>',
			'<div class="pp-sbar">',
			'<div class="pp-sbar-acts"><button type="button" class="btn primary" data-confirm-batch></button><button type="button" class="btn" data-nextbatch hidden></button></div>',
			'<div class="pp-sbar-meta"><span class="pp-sbar-info" data-batch-info role="status" aria-live="polite"></span><button type="button" class="linkbtn" data-batch-selectall hidden>Select all</button><button type="button" class="linkbtn" data-batch-uncheckall hidden>Uncheck all</button><span class="pp-sbar-uncheck" data-batch-uncheck-note aria-live="polite"></span></div>',
			'<div class="pp-sbar-other" data-sbar-other><span class="pp-sbar-scope" data-sbar-scope></span><button type="button" class="btn" data-batch-not></button><button type="button" class="btn" data-batch-else aria-expanded="false">Someone else…</button><button type="button" class="btn" data-batch-ignore title="Ignored faces will not be suggested again">Ignore</button><button type="button" class="btn" data-batch-notface title="A statue, a picture, or a pattern">Not a face</button></div>',
			'<div class="pp-sbar-pop" data-batch-else-pop hidden><span class="pp-sbar-pop-title" data-batch-else-title></span><span class="pp-fcands" data-batch-cands></span><div class="pp-else" data-batch-else-picker></div><button type="button" class="linkbtn" data-batch-else-close>Cancel</button></div>',
			"</div></section></div>",
			"<div data-look-host>",
			'<section class="pp-fband pp-fband-look" data-part="look" hidden>',
			`<div class="pp-fbh"><div class="pp-fbtitle"><h3>${esc(WORTH_CHECKING.title)}</h3><span class="pp-count" data-look-total></span></div></div>`,
			`<p class="pp-fbnote">${esc(WORTH_CHECKING.note(name))}</p>`,
			'<div class="pp-faces pp-bigfaces" data-band="look"></div>',
			'<div class="pp-sbar">',
			'<div class="pp-sbar-acts"><button type="button" class="btn primary" data-look-confirm-batch disabled></button><button type="button" class="btn" data-look-not-batch disabled></button><button type="button" class="btn" data-look-nextbatch hidden></button></div>',
			'<div class="pp-sbar-meta"><span class="pp-sbar-info" data-look-batch-info role="status" aria-live="polite"></span><button type="button" class="linkbtn" data-look-selectall hidden>Select all</button><button type="button" class="linkbtn" data-look-uncheckall hidden>Uncheck all</button><span class="pp-sbar-uncheck" data-look-uncheck-note aria-live="polite"></span></div>',
			"</div></section></div>",
			"<div data-assigned-host>",
			'<section class="pp-fband pp-fband-settled" data-part="settled" hidden>',
			`<div class="pp-fbh pp-fbh-settled"><div class="pp-fbtitle"><h3>${esc(SETTLED.title(name))}</h3><span class="pp-count" data-settled-total></span></div>`,
			`<div class="pp-settled-tools"><div class="hscroll-wrap pp-sfilters-wrap"><div class="pp-sfilters" role="group" aria-label="Filter by source">${filterPills}</div></div></div></div>`,
			'<p class="pp-note pp-fempty" data-filter-empty hidden>No faces match this filter.</p>',
			'<div class="pp-faces pp-bigfaces" data-band="settled"></div>',
			"</section>",
			'<footer class="pp-ffoot" hidden><p class="pp-alike" data-alike hidden></p><span class="pp-fwork" data-working role="status" hidden></span><span class="pp-count" data-count></span><button type="button" class="btn primary" data-yes></button><button type="button" class="btn" data-no></button>',
			'<button type="button" class="btn" data-unknown title="Ignored faces won\'t be suggested again">Ignore</button>',
			`<span class="pp-fl" data-are></span><span class="pp-fcands" data-cands>${candidatesHtml()}</span><div class="pp-else" data-other></div><span class="spacer"></span>`,
			'<button type="button" class="linkbtn" data-clear>Clear</button></footer>',
			"</div>",
		].join("");
		applyFaceCols(faceCols, { persist: false });
		syncHorizontalScroll(el.querySelector(".pp-sfilters"), {
			surface: "var(--bg)",
			compact: true,
			labelLeft: "Previous source filters",
			labelRight: "More source filters",
		});
		const assignedHost = el.querySelector("[data-assigned-host]");
		const scroller = el.closest(".area-host") ?? document.scrollingElement;
		grid.bind(assignedHost, scroller);
		const suggestedGrid = el.querySelector('[data-band="suggested"]');
		if (suggestedGrid) {
			suggestedSweep = enableSweep(suggestedGrid, {
				scroller,
				tileSelector: "button[data-sface]",
				idOf: (element) => element.dataset.sface,
				tiles: () => [...suggestedGrid.querySelectorAll("button[data-sface]:not(:disabled)")],
				isChosen: (id) => suggestedBatch.has(id),
				apply: (ids, on) => {
					if (suggestedBatch.set(openSuggested(), ids, on)) paintSuggestedBar();
				},
			});
		}
		const lookGrid = el.querySelector('[data-band="look"]');
		if (lookGrid) {
			lookSweep = enableSweep(lookGrid, {
				scroller,
				tileSelector: "button[data-lface]",
				idOf: (element) => element.dataset.lface,
				tiles: () => [...lookGrid.querySelectorAll("button[data-lface]:not(:disabled)")],
				isChosen: (id) => lookBatch.has(id),
				apply: (ids, on) => {
					if (lookBatch.set(openLook(), ids, on)) paintLookBar();
				},
			});
		}
		mountOther();
		paintSuggestedSection();
		paintLookSection();
		paint();
		fillAssigned();
	}

	/** Draws settled tiles in chunks so large libraries stay responsive. */
	function fillAssigned() {
		const mine = ++drawings;
		const settledTiles = filterSettledTiles(lists.settled.tiles, settledFilter);
		const queue = [
			{ key: SETTLED.key, tiles: [...settledTiles], at: 0 },
		];
		settling = true;
		const step = () => {
			if (mine !== drawings) return;
			let room = CHUNK;
			while (room > 0 && queue.length > 0) {
				const part = queue[0];
				const slice = part.tiles.slice(part.at, part.at + room);
				el.querySelector(`[data-band="${part.key}"]`)?.insertAdjacentHTML("beforeend", slice.map((tile) => grid.tileHtml(tile)).join(""));
				part.at += slice.length;
				room -= slice.length;
				if (part.at < part.tiles.length) continue;
				queue.shift();
			}
			if (queue.length > 0) requestAnimationFrame(step);
			else {
				settling = false;
				if (suggestWanted) addSuggested();
			}
		};
		step();
	}

	/**
	 * Reads suggestions again when the tab returns or the count changes, adding any new ones without disturbing an open
	 * batch selection.
	 */
	async function addSuggested() {
		if (!loaded || !active) return;
		const calm = () => !suggestReading && !settling && !saving && grid.count === 0;
		if (!calm()) {
			suggestWanted = true;
			return;
		}
		suggestWanted = false;
		suggestReading = true;
		const mine = reads;
		const count = suggestedCount();
		let fresh;
		try {
			fresh = await fetchSuggested();
		} catch {
			return;
		} finally {
			suggestReading = false;
		}
		if (mine !== reads || !active) return;
		if (!calm()) {
			suggestWanted = true;
			return;
		}
		suggestedFor = count;
		const known = new Set([...lists.suggested.tiles, ...lists.look.tiles, ...lists.settled.tiles].map((tile) => tile.faceId));
		const added = fresh.tiles.filter((tile) => !known.has(tile.faceId));
		const doneCount = lists.suggested.tiles.filter((tile) => tile.done).length;
		if (added.length > 0) {
			const prevVisibleIds = new Set(visibleSuggested().map((tile) => tile.faceId));
			lists.suggested.tiles.push(...added);
			const openCount = openSuggested().length;
			const liveTotal = Math.max(openCount, fresh.total ?? openCount);
			lists.suggested.total = doneCount + liveTotal;
			lists.suggested.hasMore = openCount < liveTotal;
			if (!el.querySelector('[data-part="suggested"]')) {
				suggestedBatch.reset(openSuggested(), measureBatchSize());
				draw();
			} else {
				suggestedBatch.syncReplenished(prevVisibleIds, openSuggested());
				paintSuggestedSection();
				paintHeads();
			}
			findCandidates(mine, added);
		} else {
			const openCount = openSuggested().length;
			const liveTotal = Math.max(openCount, fresh.total ?? openCount);
			lists.suggested.total = doneCount + liveTotal;
			lists.suggested.hasMore = openCount < liveTotal;
		}
		if (suggestWanted) addSuggested();
	}

	function mountOther() {
		other?.destroy();
		const host = el.querySelector("[data-other]");
		other = host
			? mountPicker(host, {
				index,
				pictures,
				exclude: new Set([shared.id]),
				label: "Who they are instead",
				placeholder: "someone else…",
				onChoose: (choice) => move(choice),
				kind: animal() ? "animal" : "person",
				species: animal() ? shared.person?.species ?? null : null,
			})
			: null;
	}

	function paintHeads() {
		const lookOpen = openLook();
		const lookSection = el.querySelector('[data-part="look"]');
		if (lookSection) {
			lookSection.hidden = lookOpen.length === 0;
			const countEl = lookSection.querySelector("[data-look-total]");
			if (countEl) {
				const lookShown = visibleLook();
				countEl.textContent = lookShown.length < lookOpen.length
					? `Showing ${fmt(lookShown.length)} of ${fmt(lookOpen.length)} faces`
					: `${fmt(lookOpen.length)} ${lookOpen.length === 1 ? "face" : "faces"}`;
			}
		}

		const counts = countSettledBySource(lists.settled.tiles);
		const settledSection = el.querySelector('[data-part="settled"]');
		if (settledSection) {
			settledSection.hidden = counts.all === 0;
			const totalEl = settledSection.querySelector("[data-settled-total]");
			if (totalEl) {
				const copies = copiesOf([{ tiles: openSettled() }]);
				totalEl.textContent = `${fmt(counts.all)} settled${copies > 0 ? ` · ${fmt(copies)} copies` : ""}`;
			}
			for (const { key } of SETTLED_FILTERS) {
				const btn = settledSection.querySelector(`[data-sfilter="${key}"]`);
				if (!btn) continue;
				const activeFilter = settledFilter === key;
				btn.classList.toggle("on", activeFilter);
				btn.setAttribute("aria-pressed", String(activeFilter));
				const span = btn.querySelector(`[data-sfcount="${key}"]`);
				if (span) span.textContent = fmt(counts[key]);
			}
			const empty = settledSection.querySelector("[data-filter-empty]");
			if (empty) empty.hidden = counts[settledFilter] > 0 || counts.all === 0;
		}

		// Show the Faces review toolbar with the dynamic density stepper whenever any face band is open.
		const topSize = el.querySelector("[data-top-size]");
		if (topSize) {
			const hasAnyOpen = openSuggested().length > 0 || lookOpen.length > 0 || counts.all > 0;
			topSize.hidden = !hasAnyOpen;
			const topNamed = topSize.querySelector("[data-top-named]");
			if (topNamed) {
				const assigned = lookOpen.length + counts.all;
				const parts = [];
				if (assigned > 0) parts.push(`${fmt(assigned)} ${assigned === 1 ? "face" : "faces"} assigned`);
				if (openSuggested().length > 0) parts.push(`${fmt(suggestedOpenTotal())} suggested`);
				topNamed.textContent = parts.join(" · ");
			}
		}
	}

	function paint() {
		paintHeads();
		const foot = el.querySelector(".pp-ffoot");
		if (!foot) return;
		const n = grid.count;
		if (n === 0 && suggestWanted) addSuggested();
		foot.hidden = n === 0 && !(saving && Date.now() - saving.since >= SAVING_LINE_MS);
		foot.classList.toggle("pp-fonly", n === 0);
		const name = first();
		foot.querySelector("[data-count]").textContent = `${fmt(n)} selected`;
		foot.querySelector("[data-yes]").textContent = `Confirm ${name}`;
		foot.querySelector("[data-no]").textContent = `Not ${name}`;
		foot.querySelector("[data-unknown]").textContent = "Ignore";
		foot.querySelector("[data-are]").textContent = n === 1 ? "Match" : "Matches";
		paintAlike();
		alikeWatch.schedule();
		paintSaving();
	}

	function paintSaving() {
		el.classList.toggle("pp-saving", Boolean(saving));
		other?.wait(Boolean(saving));
		suggestedElsePicker?.wait(Boolean(saving));
		const line = el.querySelector("[data-working]");
		if (!saving) {
			if (line) line.hidden = true;
			return;
		}
		if (saving.button?.isConnected) {
			if (saving.busy) saving.button.textContent = saving.busy;
			saving.button.setAttribute("aria-busy", "true");
		}
		const spent = Date.now() - saving.since;
		if (!line || spent < SAVING_LINE_MS) return;
		line.hidden = false;
		line.closest(".pp-ffoot").hidden = false;
		line.textContent = `${saving.doing}…${spent >= 1_500 ? ` ${fmt(Math.round(spent / 1_000))} s` : ""}`;
	}

	function markSaving(ids, on) {
		const drawn = wrappers();
		for (const id of ids) drawn.get(id)?.classList.toggle("going", on);
	}

	function paintAlike() {
		const line = el.querySelector("[data-alike]");
		if (!line) return;
		const alike = grid.alike();
		line.hidden = !(grid.count && alike.length);
		line.innerHTML = alike.length ? `${fmt(alike.length)} more ${alike.length === 1 ? "looks" : "look"} like your selection <button type="button" class="linkbtn" data-alikeall>Select them</button>` : "";
	}

	const wrappers = () => new Map([...el.querySelectorAll("[data-fw], [data-sfw]")].map((wrapper) => [wrapper.dataset.fw ?? wrapper.dataset.sfw, wrapper]));

	/**
	 * Moves confirmed assigned faces into settled (`by: "user"`). Returns undo metadata.
	 */
	function confirmInPlace(ids) {
		const want = new Set(ids);
		const moved = [];
		for (const key of [WORTH_CHECKING.key, SETTLED.key]) {
			lists[key].tiles.forEach((tile, at) => {
				if (want.has(tile.faceId)) {
					moved.push({ key, at, tile, sure: toAssignedTile({ ...tile.raw, by: "user", band: "sure" }, SETTLED.key) });
				}
			});
		}
		const drawn = wrappers();
		for (const entry of moved) {
			const { key, tile, sure } = entry;
			const wrapper = drawn.get(tile.faceId);
			if (key === SETTLED.key) {
				const idx = lists.settled.tiles.indexOf(tile);
				if (idx >= 0) lists.settled.tiles[idx] = sure;
				wrapper?.remove();
			} else {
				const idx = lists.look.tiles.indexOf(tile);
				if (idx >= 0) lists.look.tiles.splice(idx, 1);
				lists.look.total = lists.look.tiles.length;
				wrapper?.remove();
				lists.settled.tiles.unshift(sure);
				lists.settled.total = lists.settled.tiles.length;
			}
		}
		paintSettledGrid();
		grid.set(ids, false);
		return moved;
	}

	function unconfirm(moved) {
		for (const { key, at, tile, sure } of moved) {
			if (key === SETTLED.key) {
				const idx = lists.settled.tiles.indexOf(sure);
				if (idx >= 0) lists.settled.tiles[idx] = tile;
			} else {
				const idx = lists.settled.tiles.indexOf(sure);
				if (idx >= 0) lists.settled.tiles.splice(idx, 1);
				lists.settled.total = lists.settled.tiles.length;
				const place = Math.min(at, lists.look.tiles.length);
				lists.look.tiles.splice(place, 0, tile);
				lists.look.total = lists.look.tiles.length;
			}
		}
		paintLookSection();
		paintSettledGrid();
		grid.set(moved.map(({ tile }) => tile.faceId), false);
	}

	async function answer(ids, work, label, message, undo, { stay = false, button = null, busy = "", doing }) {
		if (ids.length === 0 || saving) return;
		const mine = reads;
		saving = { button, busy, doing, since: Date.now(), timer: setInterval(paintSaving, 250) };
		markSaving(ids, true);
		paint();
		let result;
		try {
			result = await work();
		} catch (error) {
			markSaving(ids, false);
			env.say(`Not saved. ${error.message}`);
			return;
		} finally {
			clearInterval(saving.timer);
			saving = null;
			button?.removeAttribute("aria-busy");
			paint();
		}
		markSaving(ids, false);
		let moved = null;
		if (stay) {
			moved = confirmInPlace(ids);
		} else {
			grid.answer(ids, label);
		}
		paintHeads();
		env.say(message, async () => {
			const dimmed = mine === reads && moved ? moved.map((entry) => entry.sure.faceId) : [];
			markSaving(dimmed, true);
			try {
				await undo(result);
			} catch (error) {
				markSaving(dimmed, false);
				throw error;
			}
			if (mine === reads) {
				if (moved) unconfirm(moved);
				else grid.unanswer(ids);
				paintHeads();
			} else if (loaded) {
				load();
			}
		}, FACE_UNDO);
		shared.reload();
	}

	const chosenIds = () => [...grid.chosen].filter((id) => !grid.tile(id)?.done);
	const said = (count) => `${fmt(count)} ${count === 1 ? "face" : "faces"}`;

	function confirm(ids, button) {
		return answer(ids, () => people.assignFaces(ids, shared.id, { surface: "person_page" }), "Confirmed", `${said(ids.length)} confirmed as ${shared.person.name}`, (result) => people.undo(result.changeSetId, "person_page"),
			{ stay: true, button, busy: "Confirming…", doing: `Confirming ${said(ids.length)} as ${shared.person.name}` });
	}

	function notThem(ids, button) {
		return answer(ids, () => people.takeAwayFaces(ids, shared.id, { surface: "person_page" }), `Not ${first()}`, `${said(ids.length)} ${ids.length === 1 ? "is" : "are"} not ${shared.person.name}`, (result) => people.undo(result.changeSetId, "person_page"),
			{ button, busy: "Saving…", doing: `Removing ${said(ids.length)} from ${shared.person.name}` });
	}

	function unknown(ids, button) {
		return answer(ids, () => people.markStranger(ids, "person_page"), "Ignored", `${said(ids.length)} ignored — won't be suggested again`, (result) => people.undo(result.changeSetId, "person_page"),
			{ button, busy: "Ignoring…", doing: `Ignoring ${said(ids.length)}` });
	}

	async function move(choice, faces = chosenIds(), button = null) {
		const bundle = people.newGroup();
		const label = choice.name ?? index.get(choice.personId)?.name ?? candidates.find((candidate) => candidate.personId === choice.personId)?.name ?? "them";
		await answer(faces, async () => {
			const toPersonId = await chosenId(env, choice, { kind: animal() ? "animal" : "person", species: shared.person?.species }, bundle, "person_page");
			await people.takeAwayFaces(faces, shared.id, { toPersonId, group: bundle, surface: "person_page" });
			index.load();
			return bundle;
		}, `Moved to ${label}`, `${said(faces.length)} moved to ${label}`, (group) => people.undoGroup(group, "person_page"), { button, doing: `Moving ${said(faces.length)} to ${label}` });
	}

	/** Applies an explicit bulk action (confirm or remove) strictly to selected Worth checking tiles without touching unchecked faces. */
	async function actOnSelectedLook(kind, button) {
		const batch = visibleLook();
		const selectedIds = batch.filter((tile) => lookBatch.has(tile.faceId)).map((tile) => tile.faceId);
		if (selectedIds.length === 0 || saving) return;
		const isConfirm = kind === "confirm";
		const doing = isConfirm
			? `Confirming ${said(selectedIds.length)} as ${shared.person.name}`
			: `Removing ${said(selectedIds.length)} from ${shared.person.name}`;
		saving = { button, busy: isConfirm ? "Confirming…" : "Saving…", doing, since: Date.now(), timer: setInterval(paintSaving, 250) };
		markSaving(selectedIds, true);
		paintSaving();
		let result;
		try {
			result = isConfirm
				? await people.assignFaces(selectedIds, shared.id, { surface: "person_page" })
				: await people.takeAwayFaces(selectedIds, shared.id, { surface: "person_page" });
		} catch (error) {
			markSaving(selectedIds, false);
			env.say(`Not saved. ${error.message}`);
			return;
		} finally {
			clearInterval(saving.timer);
			saving = null;
			button?.removeAttribute("aria-busy");
			paintSaving();
			paintLookBar();
		}
		const message = isConfirm
			? `${said(selectedIds.length)} confirmed as ${shared.person.name}`
			: `${said(selectedIds.length)} ${selectedIds.length === 1 ? "is" : "are"} not ${shared.person.name}`;
		env.say(message, async () => {
			if (result?.changeSetId) await people.undo(result.changeSetId, "person_page");
			shared.reload();
			await refreshAll();
		}, FACE_UNDO);
		shared.reload();
		await refreshAll();
	}

	/** Fetches the next server page of suggested faces on demand when advancing past loaded tiles, then advances the visible batch. */
	async function advanceSuggestedBatch() {
		const open = openSuggested();
		const nextEnd = suggestedBatch.offset + (suggestedBatch.size * 2);
		if (nextEnd > open.length && lists.suggested.hasMore && !loadingMoreSuggested) {
			loadingMoreSuggested = true;
			const mine = reads;
			// Request from the live count of still-open loaded tiles so server-side shrinkage after partial
			// batch removals (actOnSuggestedTargets / moveBatchTile) never skips shifted tail suggestions.
			const requestOffset = open.length;
			try {
				const more = await fetchSuggested(requestOffset);
				if (mine !== reads) return;
				const seen = new Set(lists.suggested.tiles.map((tile) => tile.faceId));
				for (const tile of more.tiles) {
					if (!seen.has(tile.faceId)) {
						seen.add(tile.faceId);
						lists.suggested.tiles.push(tile);
					}
				}
				const nextOpenCount = openSuggested().length;
				const doneCount = lists.suggested.tiles.length - nextOpenCount;
				const liveTotal = Math.max(nextOpenCount, more.total);
				lists.suggested.total = doneCount + liveTotal;
				lists.suggested.hasMore = more.hasMore && nextOpenCount < liveTotal;
			} catch {
				// Fall back to cycling already-loaded suggestions if fetching the next page fails.
			} finally {
				loadingMoreSuggested = false;
			}
		}
		suggestedBatch.advance(openSuggested());
		paintSuggestedSection();
	}

	/** Confirms a visible Suggested batch in one undoable group: selected -> assign, unchecked -> not <Name>. */
	async function confirmVisibleBatch(batchState, openFn, button) {
		const batch = batchState.visible(openFn());
		if (batch.length === 0 || saving) return;
		const yesIds = batch.filter((tile) => batchState.has(tile.faceId)).map((tile) => tile.faceId);
		const noIds = batch.filter((tile) => !batchState.has(tile.faceId)).map((tile) => tile.faceId);
		const allIds = batch.map((tile) => tile.faceId);
		const bundle = people.newGroup();
		const doing = yesIds.length > 0 ? `Confirming ${said(yesIds.length)} as ${shared.person.name}` : `Marking ${said(noIds.length)} as not ${shared.person.name}`;
		saving = { button, busy: "Saving…", doing, since: Date.now(), timer: setInterval(paintSaving, 250) };
		markSaving(allIds, true);
		paintSaving();
		try {
			if (yesIds.length > 0) await people.assignFaces(yesIds, shared.id, { group: bundle, surface: "person_page" });
			if (noIds.length > 0) await people.takeAwayFaces(noIds, shared.id, { group: bundle, surface: "person_page" });
		} catch (error) {
			markSaving(allIds, false);
			env.say(`Not saved. ${error.message}`);
			return;
		} finally {
			clearInterval(saving.timer);
			saving = null;
			button?.removeAttribute("aria-busy");
			paintSaving();
			paintSuggestedBar();
			paintLookBar();
		}
		const message = yesIds.length > 0 && noIds.length > 0
			? `${said(yesIds.length)} confirmed as ${shared.person.name}, ${fmt(noIds.length)} marked as not ${first()}`
			: yesIds.length > 0
				? `${said(yesIds.length)} confirmed as ${shared.person.name}`
				: `${said(noIds.length)} marked as not ${shared.person.name}`;
		env.say(message, async () => {
			await people.undoGroup(bundle, "person_page");
			shared.reload();
			await refreshAll();
		}, FACE_UNDO);
		shared.reload();
		await refreshAll();
	}

	/** Applies an immediate secondary action (Not <Name>, Someone else, Ignore, or Not a face) to unchecked or all visible Suggested faces. */
	async function actOnSuggestedTargets(kind, { choice = null, button = null } = {}) {
		const batch = visibleSuggested();
		if (batch.length === 0 || saving) return;
		const { ids } = batchSecondaryTargets(batch, (id) => suggestedBatch.has(id));
		if (ids.length === 0) return;
		const name = shared.person.name;
		const targetLabel = choice
			? (choice.name ?? index.get(choice.personId)?.name ?? suggestedElseCands.find((c) => c.personId === choice.personId)?.name ?? "them")
			: "";
		const doing = kind === "not"
			? `Marking ${said(ids.length)} as not ${name}`
			: kind === "move"
				? `Moving ${said(ids.length)} to ${targetLabel}`
				: kind === "ignore"
					? `Ignoring ${said(ids.length)}`
					: `Marking ${said(ids.length)} as not a face`;
		saving = { button, busy: "Saving…", doing, since: Date.now(), timer: setInterval(paintSaving, 250) };
		markSaving(ids, true);
		paintSaving();
		let message = "";
		let undoWork = null;
		let doneLabel = "";
		try {
			if (kind === "not") {
				const res = await people.takeAwayFaces(ids, shared.id, { surface: "person_page" });
				message = `${said(ids.length)} marked as not ${name}`;
				doneLabel = `Not ${first()}`;
				undoWork = () => people.undo(res.changeSetId, "person_page");
			} else if (kind === "move" && choice) {
				const bundle = people.newGroup();
				const toPersonId = await chosenId(env, choice, { kind: animal() ? "animal" : "person", species: shared.person?.species }, bundle, "person_page");
				await people.takeAwayFaces(ids, shared.id, { toPersonId, group: bundle, surface: "person_page" });
				index.load();
				message = `${said(ids.length)} moved to ${targetLabel}`;
				doneLabel = `Moved to ${targetLabel}`;
				undoWork = async () => {
					await people.undoGroup(bundle, "person_page");
					index.load();
				};
			} else if (kind === "ignore") {
				const res = await people.markStranger(ids, "person_page");
				message = `${said(ids.length)} ignored. ${ids.length === 1 ? "It" : "They"} will not be suggested again.`;
				doneLabel = "Ignored";
				undoWork = () => people.undo(res.changeSetId, "person_page");
			} else if (kind === "notface") {
				const res = await people.markNotFace(ids, "person_page");
				message = `${said(ids.length)} marked as not a face`;
				doneLabel = "Not a face";
				undoWork = () => people.undo(res.changeSetId, "person_page");
			} else {
				return;
			}
		} catch (error) {
			markSaving(ids, false);
			env.say(`Not saved. ${error.message}`);
			return;
		} finally {
			clearInterval(saving.timer);
			saving = null;
			button?.removeAttribute("aria-busy");
			paintSaving();
			paintSuggestedBar();
			paintLookBar();
		}
		closeSuggestedElse();
		const actedAll = ids.length >= batch.length;
		if (actedAll) {
			await refreshAll();
		} else {
			const prevVisible = new Set(batch.map((entry) => entry.faceId));
			const actedSet = new Set(ids);
			for (const tile of lists.suggested.tiles) {
				if (actedSet.has(tile.faceId)) tile.done = doneLabel;
			}
			suggestedBatch.syncReplenished(prevVisible, openSuggested());
			paintSuggestedSection();
			paintHeads();
		}
		env.say(message, async () => {
			await undoWork();
			shared.reload();
			await refreshAll();
		}, FACE_UNDO);
		shared.reload();
	}

	/** Moves one face from Suggested or Worth checking directly to its runner-up person in one click with undo. */
	async function moveBatchTile(listTiles, batchState, openFn, paintSection, faceId, personId, button = null) {
		if (!faceId || !personId || saving) return;
		const label = index.get(personId)?.name ?? "them";
		const bundle = people.newGroup();
		saving = { button, busy: "Moving…", doing: `Moving 1 face to ${label}`, since: Date.now(), timer: setInterval(paintSaving, 250) };
		markSaving([faceId], true);
		paintSaving();
		try {
			await people.takeAwayFaces([faceId], shared.id, { toPersonId: personId, group: bundle, surface: "person_page" });
			index.load();
		} catch (error) {
			markSaving([faceId], false);
			env.say(`Not saved. ${error.message}`);
			return;
		} finally {
			clearInterval(saving.timer);
			saving = null;
			button?.removeAttribute("aria-busy");
			paintSaving();
		}
		const prevVisible = new Set(batchState.visible(openFn()).map((entry) => entry.faceId));
		const tile = listTiles.find((entry) => entry.faceId === faceId);
		if (tile) tile.done = `Moved to ${label}`;
		batchState.syncReplenished(prevVisible, openFn());
		paintSection();
		paintHeads();
		env.say(`1 face moved to ${label}`, async () => {
			await people.undoGroup(bundle, "person_page");
			shared.reload();
			await refreshAll();
		}, FACE_UNDO);
		shared.reload();
		if (listTiles === lists.suggested.tiles) await refreshAll();
	}

	/** Keeps one Worth checking tile on <Name> in one click, replenishing the visible batch without disturbing unchecked exceptions. */
	async function keepLookTile(faceId, button = null) {
		if (!faceId || saving) return;
		const mine = reads;
		saving = { button, busy: "Confirming…", doing: `Confirming 1 face as ${shared.person.name}`, since: Date.now(), timer: setInterval(paintSaving, 250) };
		markSaving([faceId], true);
		paintSaving();
		let result;
		try {
			result = await people.assignFaces([faceId], shared.id, { surface: "person_page" });
		} catch (error) {
			markSaving([faceId], false);
			env.say(`Not saved. ${error.message}`);
			return;
		} finally {
			clearInterval(saving.timer);
			saving = null;
			button?.removeAttribute("aria-busy");
			paintSaving();
		}
		markSaving([faceId], false);
		const prevVisible = new Set(visibleLook().map((entry) => entry.faceId));
		const moved = confirmInPlace([faceId]);
		lookBatch.syncReplenished(prevVisible, openLook());
		paintLookSection();
		paintHeads();
		env.say(`1 face confirmed as ${shared.person.name}`, async () => {
			await people.undo(result.changeSetId, "person_page");
			if (mine === reads) {
				const prevUndo = new Set(visibleLook().map((entry) => entry.faceId));
				unconfirm(moved);
				lookBatch.syncReplenished(prevUndo, openLook());
				paintLookSection();
				paintHeads();
			} else if (loaded) {
				load();
			}
		}, FACE_UNDO);
		shared.reload();
	}

	/** Marks one Worth checking tile as Not <Name> in one click, replenishing the visible batch cleanly. */
	async function removeLookTile(faceId, button = null) {
		if (!faceId || saving) return;
		const mine = reads;
		saving = { button, busy: "Saving…", doing: `Removing 1 face from ${shared.person.name}`, since: Date.now(), timer: setInterval(paintSaving, 250) };
		markSaving([faceId], true);
		paintSaving();
		let result;
		try {
			result = await people.takeAwayFaces([faceId], shared.id, { surface: "person_page" });
		} catch (error) {
			markSaving([faceId], false);
			env.say(`Not saved. ${error.message}`);
			return;
		} finally {
			clearInterval(saving.timer);
			saving = null;
			button?.removeAttribute("aria-busy");
			paintSaving();
		}
		markSaving([faceId], false);
		const prevVisible = new Set(visibleLook().map((entry) => entry.faceId));
		const tile = lists.look.tiles.find((entry) => entry.faceId === faceId);
		if (tile) tile.done = `Not ${first()}`;
		lookBatch.syncReplenished(prevVisible, openLook());
		paintLookSection();
		paintHeads();
		env.say(`1 face is not ${shared.person.name}`, async () => {
			await people.undo(result.changeSetId, "person_page");
			if (mine === reads) {
				const prevUndo = new Set(visibleLook().map((entry) => entry.faceId));
				if (tile) tile.done = null;
				lookBatch.syncReplenished(prevUndo, openLook());
				paintLookSection();
				paintHeads();
			} else if (loaded) {
				load();
			}
		}, FACE_UNDO);
		shared.reload();
	}

	function toggleSuggestedFace(faceId, range = false) {
		if (suggestedBatch.toggle(openSuggested(), faceId, chooseFaces, range)) paintSuggestedBar();
	}

	function toggleLookFace(faceId, range = false) {
		if (lookBatch.toggle(openLook(), faceId, chooseFaces, range)) paintLookBar();
	}

	function openBatchFaceView(listTiles, batchTiles, batchState, openFn, paintSection, onToggle, onMove, faceId) {
		const byId = new Map(batchTiles.map((tile) => [tile.faceId, tile]));
		const tile = byId.get(faceId);
		if (!tile?.minnexItemId) return;
		let dirty = false;
		openFaceView({
			env,
			faceId,
			minnexItemId: tile.minnexItemId,
			ids: batchTiles.map((entry) => entry.faceId),
			itemOf: (id) => byId.get(id)?.minnexItemId,
			looksLikeOf: (id) => byId.get(id)?.looksLike ?? null,
			select: {
				has: (id) => batchState.has(id),
				toggle: (id) => onToggle(id, false),
			},
			onReassign: (id, personId) => onMove(id, personId),
			review: {
				personId: shared.id,
				personName: first(),
				kind: animal() ? "animal" : "person",
				species: animal() ? shared.person?.species ?? null : null,
				surface: "person_page",
				onDecided: (decidedFaceId, action) => {
					dirty = true;
					const prevVisible = new Set(batchState.visible(openFn()).map((entry) => entry.faceId));
					const decidedTile = listTiles.find((entry) => entry.faceId === decidedFaceId);
					if (decidedTile) {
						decidedTile.done = action?.kind === "confirm" ? `Confirmed as ${first()}` : "Updated";
					}
					batchState.syncReplenished(prevVisible, openFn());
					paintSection();
					paintHeads();
				},
				onUndone: async () => {
					dirty = false;
					shared.reload();
					await refreshAll();
				},
			},
			onClose: () => {
				if (!dirty) return;
				dirty = false;
				shared.reload();
				refreshAll();
			},
			forPerson: shared.id,
		});
	}

	el.addEventListener("mousedown", (event) => {
		if (event.target.closest("button[data-sface], button[data-lface]")) event.preventDefault();
	});

	el.addEventListener("click", async (event) => {
		const button = event.target.closest("button");
		if (!button || button.disabled) return;
		const d = button.dataset;
		if (d.faceColsStep) {
			const delta = Number(d.faceColsStep);
			if (Number.isFinite(delta) && delta !== 0) {
				applyFaceCols(faceCols + delta, { persist: true });
			}
		} else if (d.sfilter) {
			settledFilter = d.sfilter;
			paintHeads();
			paintSettledGrid();
		} else if (d.sface) {
			toggleSuggestedFace(d.sface, event.shiftKey);
		} else if (d.slook) {
			openBatchFaceView(lists.suggested.tiles, visibleSuggested(), suggestedBatch, openSuggested, paintSuggestedSection, toggleSuggestedFace, (id, personId) => moveBatchTile(lists.suggested.tiles, suggestedBatch, openSuggested, paintSuggestedSection, id, personId), d.slook);
		} else if (d.smove) {
			const [faceId, personId] = d.smove.split("|");
			await moveBatchTile(lists.suggested.tiles, suggestedBatch, openSuggested, paintSuggestedSection, faceId, personId, button);
		} else if ("nextbatch" in d) {
			closeSuggestedElse();
			await advanceSuggestedBatch();
		} else if ("confirmBatch" in d) {
			closeSuggestedElse();
			confirmVisibleBatch(suggestedBatch, openSuggested, button);
		} else if ("batchSelectall" in d) {
			if (suggestedBatch.selectAll(openSuggested())) paintSuggestedBar();
		} else if ("batchUncheckall" in d) {
			if (suggestedBatch.uncheckAll()) paintSuggestedBar();
		} else if ("batchNot" in d) {
			await actOnSuggestedTargets("not", { button });
		} else if ("batchElse" in d) {
			if (suggestedElseOpen) {
				closeSuggestedElse();
				paintSuggestedBar();
			} else {
				openSuggestedElse();
			}
		} else if ("batchElseClose" in d) {
			closeSuggestedElse();
			paintSuggestedBar();
			el.querySelector("[data-batch-else]")?.focus?.({ preventScroll: true });
		} else if (d.batchPerson) {
			await actOnSuggestedTargets("move", { choice: { personId: d.batchPerson }, button });
		} else if ("batchIgnore" in d) {
			await actOnSuggestedTargets("ignore", { button });
		} else if ("batchNotface" in d) {
			await actOnSuggestedTargets("notface", { button });
		} else if (d.lface) {
			toggleLookFace(d.lface, event.shiftKey);
		} else if (d.llook) {
			openBatchFaceView(lists.look.tiles, visibleLook(), lookBatch, openLook, paintLookSection, toggleLookFace, (id, personId) => moveBatchTile(lists.look.tiles, lookBatch, openLook, paintLookSection, id, personId), d.llook);
		} else if ("lookNextbatch" in d) {
			lookBatch.advance(openLook());
			paintLookSection();
		} else if ("lookConfirmBatch" in d) {
			await actOnSelectedLook("confirm", button);
		} else if ("lookNotBatch" in d) {
			await actOnSelectedLook("not", button);
		} else if ("lookSelectall" in d) {
			if (lookBatch.selectAll(openLook())) paintLookBar();
		} else if ("lookUncheckall" in d) {
			if (lookBatch.uncheckAll()) paintLookBar();
		} else if ("quickReview" in d) {
			openReviewFacesModal({
				env,
				personId: shared.id,
				personName: first(),
				onClosed: (didChange) => {
					if (didChange) {
						shared.reload();
						refreshAll();
					}
				},
			});
		} else if (d.cover) {
			shared.write(() => people.update(shared.id, { coverFaceId: d.cover }), "", { quiet: true });
		} else if (d.keep) {
			await keepLookTile(d.keep, button);
		} else if (d.notOne) {
			await removeLookTile(d.notOne, button);
		} else if (d.move) {
			const [faceId, personId] = d.move.split("|");
			await moveBatchTile(lists.look.tiles, lookBatch, openLook, paintLookSection, faceId, personId, button);
		} else if (d.person) {
			move({ personId: d.person }, chosenIds(), button);
		} else if ("yes" in d) {
			confirm(chosenIds(), button);
		} else if ("no" in d) {
			notThem(chosenIds(), button);
		} else if ("unknown" in d) {
			unknown(chosenIds(), button);
		} else if ("alikeall" in d) {
			grid.set(grid.alike(), true);
		} else if ("clear" in d) {
			grid.clear();
		}
	});

	const onKey = (event) => {
		if (event.key !== "Escape" || document.body.classList.contains("app-modal-open")) return;
		if (suggestedElseOpen) {
			event.preventDefault();
			closeSuggestedElse();
			paintSuggestedBar();
			el.querySelector("[data-batch-else]")?.focus?.({ preventScroll: true });
			return;
		}
		if (!grid || grid.count === 0) return;
		event.preventDefault();
		grid.clear();
	};

	const startResizeWatch = () => {
		if (resizeObserver || typeof globalThis.ResizeObserver !== "function") return;
		resizeObserver = new globalThis.ResizeObserver(() => {
			if (!loaded || !active) return;
			const nextBucket = currentModalityBucket();
			if (nextBucket !== activeBucket) applyFaceCols(null, { persist: false });
			const nextSize = measureBatchSize();
			const suggChanged = suggestedBatch.resize(openSuggested(), nextSize);
			const lookChanged = lookBatch.resize(openLook(), nextSize);
			if (suggChanged) paintSuggestedSection();
			if (lookChanged) paintLookSection();
		});
		resizeObserver.observe(el);
	};

	return {
		el,
		render() {
			const back = !active;
			if (back) {
				active = true;
				document.addEventListener("keydown", onKey);
				globalThis.window?.addEventListener?.("resize", onWindowResize, { passive: true });
				startResizeWatch();
			}
			if (!loaded && !el.dataset.loading) {
				el.dataset.loading = "1";
				load().finally(() => delete el.dataset.loading);
			} else if (loaded && (back || suggestedCount() !== suggestedFor)) {
				applyFaceCols(null, { persist: false });
				addSuggested();
			}
		},
		leave() {
			active = false;
			closeSuggestedElse();
			document.removeEventListener("keydown", onKey);
			globalThis.window?.removeEventListener?.("resize", onWindowResize);
			grid?.clear();
		},
		destroy() {
			other?.destroy();
			closeSuggestedElse();
			destroyHorizontalScrolls(el);
			resizeObserver?.disconnect();
			resizeObserver = null;
			loaded = false;
			reads += 1;
			drawings += 1;
			document.removeEventListener("keydown", onKey);
			globalThis.window?.removeEventListener?.("resize", onWindowResize);
			alikeWatch?.stop();
			suggestedSweep?.stop();
			suggestedSweep = null;
			lookSweep?.stop();
			lookSweep = null;
			grid?.destroy();
		},
	};
}
