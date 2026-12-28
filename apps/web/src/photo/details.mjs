// The details (FR-12-004): who is in the photo, when and where it was taken and how the library knows, its title,
// what the AI saw, the weather, the colours, how it was captured, its stack, its files and every change made to it.
// Values change where they are, and each says where it came from. The rows are built in the rows-*.mjs modules; this
// one reads the engine, draws them in sections in the viewer's order, each open or closed to one line, and keeps what
// is being edited. It draws the caption that travels with the photo too, and serves the buttons of the photo view
// that change the photo.
import { engine } from "../engine/index.mjs";
import { DETAIL_PARTS } from "../engine/items.mjs";
import { faceCropUrl } from "../engine/places.mjs";
import { detectDatedPhotoAgeHint } from "../people/face-age.mjs";
import { esc } from "../ui/format.mjs";
import { moveKey } from "../ui/order.mjs";
import { attachReorder } from "../ui/reorder.mjs";
import { captionHtml, captionOf } from "./caption.mjs";
import { createActions } from "./details-actions.mjs";
import { atPlaceLabel, atRows, headlinePlace, journeyRows, otherPositions, peopleLine, peopleRows, placeForm, placeOf, placeRows, whenLine } from "./rows-place.mjs";
import { historyLine, historyRows, mergeHistory } from "./rows-history.mjs";
import { filesRows } from "./rows-files.mjs";
import { cameraLine, cameraRow, captureRow, colorRows, exposureRow, formatRow, lookLine, originRow, videoRow } from "./rows-look.mjs";
import { exportLine, exportRow, keywordForm, keywordRow, kindRow, qualityRow, sensitiveLine, sensitiveRow, sourceRow, textForm, textFormValue, textRow, titleRows, headerTitle, wordsLine } from "./rows-about.mjs";
import { faceLines, stackLine, stackRows } from "./rows-stack.mjs";
import { ageGuideBounds, ageGuideEstimate, ageGuidePeople, ageGuideSelectPerson, ageGuideStep, ageGuideSwitchUnit, createAgeGuideState, heading, otherTimes, shownDay, takenForm, takenOf, takenRows, undatedAgeHint } from "./rows-taken.mjs";
import { appleLine, appleRows } from "./rows-apple.mjs";
import { foodRow } from "./rows-food.mjs";
import { weatherLine, weatherRows } from "./rows-weather.mjs";
import { FORM_SECTION, SECTIONS, sectionHtml, sectionsInOrder } from "./sections.mjs";
import { joinDot } from "./words.mjs";

const WHY = (field) => ` <button type="button" class="pv-why" data-act="why" data-arg="${esc(field)}" aria-label="Metadata sources" data-tip="Metadata sources">i</button>`;

/** The people in a photo: the ones named in it and the owners of its faces. */
function peopleOf(detail) {
	const ids = new Set((detail.faces?.people ?? []).map((person) => person.personId));
	for (const face of detail.faces?.faces ?? []) if (face.owner?.personId) ids.add(face.owner.personId);
	return [...ids];
}

/**
 * @param {HTMLElement} aside  the details
 * @param {{ hooks: object, veiled: () => boolean, close: () => void, follow: (id: string) => void, changed: (what?: object) => void,
 *   forgetReveal: (id: string) => void, detailChanged: (detail: object) => void, isStackTile: () => boolean, stackCount: () => number,
 *   stackLevel?: () => string, caption?: HTMLElement, surfaces?: HTMLElement[],
 *   layout?: () => { order: string[], hidden: string[], start: "open" | "closed" }, setOrder?: (order: string[], message: string) => void }} api
 *   `caption`: where the caption is drawn. `surfaces`: other parts of the photo view whose buttons change the photo
 *   (the caption's chips, the film strip's label, the toolbar). `layout`: the order of the sections, the hidden ones,
 *   and whether they start open (all open, in their own order, without it). `setOrder`: keeps a new order, with what
 *   to tell the user about a move made with the keys.
 */
export function createDetails(aside, api) {
	const hooks = api.hooks;
	const has = (name) => typeof hooks[name] === "function";
	/** `open`: the sections the user opened or closed on this photo; the others start as the layout says. */
	const state = { id: null, tile: null, detail: null, failed: false, editing: "", cache: {}, history: null, historyAll: false, keywordsAll: false, names: new Map(), cards: new Map(), request: 0, levelStack: null, withStack: false, reading: null, stackRead: null, open: new Map() };
	/**
	 * The read of the detail of the photo shown; the one of the photo the view moves to; and the reads ahead, by photo,
	 * of the photos around it it may move to next, the one it left among them.
	 */
	let reading = null;
	let upcoming = null;
	const aheads = new Map();
	/** Everyone in the library, read lazily only when the user expands "Guide with age". */
	let libraryPeople = null;
	let libraryPeopleRead = null;
	const layout = () => api.layout?.() ?? { order: [], hidden: [], start: "open" };
	/** A redraw asked for while a section is being dragged waits for the drop. */
	let held = false;

	// ---------- reading ----------
	/** Reads everyone in the library on demand for the inline "Guide with age" person picker. */
	function loadLibraryPeople() {
		if (libraryPeople) return Promise.resolve(libraryPeople);
		if (!libraryPeopleRead) {
			libraryPeopleRead = (async () => {
				const found = [];
				for (let offset = 0; ; offset += 2000) {
					const page = await engine.client.get(`/people?offset=${offset}&limit=2000`, { surface: "photo-age-guide" });
					const batch = page?.people ?? [];
					found.push(...batch);
					if (found.length >= (page?.page?.total ?? 0) || batch.length === 0) break;
				}
				libraryPeople = found;
				return found;
			})().catch(() => []).finally(() => {
				libraryPeopleRead = null;
			});
		}
		return libraryPeopleRead;
	}

	const currentAgeGuidePeople = () => ageGuidePeople(state.detail, state.cards, libraryPeople ?? []);

	/** The names of the people in the photo, from their cards: one request for those not asked for yet. */
	async function loadNames(detail) {
		const list = peopleOf(detail);
		try {
			const cards = await engine.personCards.many(list);
			list.forEach((personId, at) => {
				if (!cards[at]) return;
				state.names.set(personId, cards[at].name ?? "");
				state.cards.set(personId, cards[at]);
			});
		} catch {
			// People whose names cannot be read are left out of the row.
		}
	}

	/**
	 * The history of the detail: its newest lines, with the older ones already read when all of it is open. When the
	 * photo has more or fewer changes than before, the older lines may have changed too (one was put back), so they are read again.
	 * @returns {boolean} whether the older lines have to be read again
	 */
	function readHistory(detail) {
		const newest = detail.history ?? [];
		const total = detail.historyTotal ?? newest.length;
		const again = state.historyAll && state.history !== null && state.history.total !== total;
		state.history = { entries: state.historyAll && !again ? mergeHistory(newest, state.history?.entries ?? []) : newest, total };
		return again;
	}

	/** "Show all": the older lines, page by page, up to a thousand. A refresh keeps them and reads no page again. */
	async function loadAllHistory() {
		const id = state.id;
		try {
			while (state.history.entries.length < state.history.total && state.history.entries.length < 1000) {
				const page = await engine.items.history(id, { offset: state.history.entries.length, limit: 50 });
				if (id !== state.id || !page.entries?.length) break;
				state.history = { entries: mergeHistory(state.history.entries, page.entries), total: page.total };
			}
		} catch {
			// The lines that were read stay.
		}
	}

	/** The stack the slider's step folds the photo into, read apart: the rest of the column does not wait for it. */
	async function applyLevelStack(read, my) {
		try {
			const levelStack = await read;
			// The detail it belongs to may still be on its way.
			if (!state.detail) await state.reading;
			// Only the stack read last stands: the photo may have left its stack meanwhile.
			if (my !== state.request || read !== state.stackRead || !levelStack || !state.detail) return;
			state.levelStack = levelStack;
			state.detail.stack = levelStack;
			render();
			api.detailChanged(state.detail);
		} catch {
			// A stack that cannot be read leaves the photo without its stack row and strip.
		}
	}

	/**
	 * Starts reading the detail of a photo, with the names of its people. Only a stack tile shows a stack. Above bursts,
	 * the stack is the one the slider's step folds the photo into, read by its own request; at bursts it is the detail's
	 * own part. `answer` is the detail once it is there, so a photo read ahead shows with it at once.
	 */
	function startRead(id, stacked) {
		const level = api.stackLevel?.() ?? "bursts";
		const above = level !== "bursts" && level !== "photos";
		const controller = new AbortController();
		const readStack = stacked && above ? engine.items.stackAt(id, level, { signal: controller.signal }) : null;
		readStack?.catch(() => {});
		// `stale`: the engine told of a change that may concern the photo after the read started. `changed`: the view
		// changed its detail since (its stack taken out): it no longer is the read of the photo on its tile.
		const read = { id, level, stacked, withStack: stacked && !above, readStack, controller, answer: null, error: null, stopped: false, stale: false, changed: false };
		read.done = engine.items.get(id, read.withStack ? DETAIL_PARTS : DETAIL_PARTS.filter((part) => part !== "stack"), { signal: controller.signal })
			.then(async (answer) => {
				const detail = answer.minnexItem;
				const resolved = detail.listing?.minnexItemId;
				if (detail.state !== "deleted" && (!resolved || resolved === id)) await loadNames(detail);
				read.answer = detail;
				return true;
			})
			.catch((error) => {
				read.error = error;
				return false;
			});
		return read;
	}

	/** A read no longer wanted: its requests stop, and it is never taken. */
	const stop = (read) => {
		if (!read) return;
		read.stopped = true;
		read.controller.abort();
	};

	/** Whether a read is of a photo as it would show now (on a stack tile or not, at the slider's step), and still stands. */
	const usable = (read, id, stacked) => read?.id === id && !read.stopped && !read.changed && read.error === null && read.stacked === stacked && read.level === (api.stackLevel?.() ?? "bursts");

	/** Whether a read started ahead is of the photo shown, as it is shown now, and still stands. */
	const fits = (read, id) => usable(read, id, api.isStackTile());

	/** A read of a photo as it would show now, already asked for: the photo shown, the one moved to or one ahead. */
	const known = (id, stacked) => [reading, upcoming, aheads.get(id)].find((read) => usable(read, id, stacked)) ?? null;

	/** Reads the detail of the photo again, or takes the read started ahead for it. A later read that fails leaves what is shown as it is. */
	function readDetail(options) {
		state.reading = readDetailNow(options);
		return state.reading;
	}

	/**
	 * The read of the photo shown from now on. The one of the photo left is kept among the reads ahead when it has
	 * answered, so stepping back shows that photo with its details at once; any other stops.
	 */
	function adopt(read) {
		if (reading && reading !== read) {
			if (reading.id !== read.id && reading.answer && usable(reading, reading.id, reading.stacked)) {
				if (aheads.get(reading.id) !== reading) stop(aheads.get(reading.id));
				aheads.set(reading.id, reading);
			} else stop(reading);
		}
		if (upcoming === read) upcoming = null;
		if (aheads.get(read.id) === read) aheads.delete(read.id);
		reading = read;
		state.withStack = read.withStack;
		state.stackRead = read.readStack;
	}

	async function readDetailNow({ quiet = false, read = null } = {}) {
		const my = ++state.request;
		const taken = read ?? startRead(state.id, api.isStackTile());
		adopt(taken);
		await taken.done;
		if (my === state.request) settle(taken, my, quiet);
	}

	/** A read that has answered: its detail is drawn, or a first read that failed says so. */
	function settle(read, my, quiet) {
		try {
			if (!read.answer) throw read.error;
			take(read, my);
		} catch (error) {
			if (error?.name === "AbortError" || my !== state.request) return;
			if (!state.detail || !quiet) {
				state.failed = state.detail === null;
				if (state.failed) render();
			}
		}
	}

	/** The detail read for the photo shown is drawn, with its caption, and told to the photo view. */
	function take(read, my) {
		const detail = read.answer;
		if (detail.state === "deleted") {
			api.close();
			return;
		}
		const resolved = detail.listing?.minnexItemId;
		if (resolved && resolved !== read.id) {
			api.follow(resolved);
			return;
		}
		// Until the new stack arrives, the one read before stands when the photo is one of its frames: stepping from
		// frame to frame keeps the strip.
		const shownId = resolved ?? read.id;
		const before = state.levelStack;
		if (read.readStack && before?.level === read.level && (before.members ?? []).some((member) => member.minnexItemId === shownId)) detail.stack = { ...before, isCover: before.coverMinnexItemId === shownId };
		else if (!read.readStack) state.levelStack = null;
		const olderAgain = readHistory(detail);
		state.detail = detail;
		state.failed = false;
		render();
		api.detailChanged(detail);
		if (olderAgain) loadAllHistory().then(render);
		if (read.readStack) applyLevelStack(read.readStack, my);
	}

	// ---------- drawing ----------
	function snapshotForm() {
		const form = aside.querySelector("form[data-form]");
		if (!form) return null;
		const active = document.activeElement;
		const inForm = active && form.contains(active);
		const ageGuideKind = inForm ? active?.dataset?.ageGuide : null;
		return {
			name: form.dataset.form,
			values: Object.fromEntries([...form.elements].filter((el) => el.name).map((el) => [el.name, el.type === "checkbox" ? el.checked : el.value])),
			focus: inForm && active?.name ? { name: active.name, start: active.selectionStart, end: active.selectionEnd } : null,
			ageGuideFocus: ageGuideKind ? {
				kind: ageGuideKind,
				val: active.dataset.ageVal ?? "",
				delta: active.dataset.ageDelta ?? "",
				prec: active.dataset.agePrec ?? "",
			} : null,
			suggestions: form.querySelector("[data-sugg]")?.innerHTML ?? "",
		};
	}

	function restoreForm(snapshot) {
		const form = snapshot && aside.querySelector(`form[data-form="${snapshot.name}"]`);
		if (!form) return;
		for (const el of form.elements) {
			if (!el.name || !(el.name in snapshot.values)) continue;
			if (el.type === "checkbox") el.checked = snapshot.values[el.name];
			else el.value = snapshot.values[el.name];
		}
		const list = form.querySelector("[data-sugg]");
		if (list && snapshot.suggestions) {
			list.innerHTML = snapshot.suggestions;
			list.hidden = false;
		}
		form.querySelector('[name="h"]')?.toggleAttribute("disabled", form.querySelector('[name="only"]')?.checked === true);
		actions.formChanged(form);
		if (snapshot.focus) {
			const el = form.elements[snapshot.focus.name];
			el?.focus({ preventScroll: true });
			if (snapshot.focus.start != null) el?.setSelectionRange?.(snapshot.focus.start, snapshot.focus.end);
		} else if (snapshot.ageGuideFocus) {
			const { kind, val, delta, prec } = snapshot.ageGuideFocus;
			const target = [...form.querySelectorAll("[data-age-guide]")].find((el) => el.dataset.ageGuide === kind
				&& (el.dataset.ageVal ?? "") === val
				&& (el.dataset.ageDelta ?? "") === delta
				&& (el.dataset.agePrec ?? "") === prec);
			target?.focus({ preventScroll: true });
		}
	}

	/**
	 * The control that has the focus, in the details or the caption, found again after a redraw by what it does, or a
	 * section's grip by its section.
	 */
	function focusedControl() {
		const active = document.activeElement;
		const { act, arg, sgrip } = active?.dataset ?? {};
		const holder = act || sgrip ? [aside, api.caption].find((el) => el?.contains(active)) : null;
		if (!holder) return null;
		return sgrip
			? { holder, selector: "[data-sgrip]", same: (el) => el.dataset.sgrip === sgrip }
			: { holder, selector: "[data-act]", same: (el) => el.dataset.act === act && el.dataset.arg === arg };
	}

	function render() {
		// A section on the move is not drawn away from under the pointer.
		if (reorder?.dragging) {
			held = true;
			return;
		}
		held = false;
		const snapshot = snapshotForm();
		const control = snapshot ? null : focusedControl();
		const top = aside.scrollTop;
		aside.innerHTML = html();
		aside.scrollTop = top;
		if (api.caption) api.caption.innerHTML = captionView();
		restoreForm(snapshot);
		if (control) [...control.holder.querySelectorAll(control.selector)].find(control.same)?.focus({ preventScroll: true });
		// A form that opened with what is known already can be saved.
		for (const form of aside.querySelectorAll("form[data-form]")) actions.formChanged(form);
	}

	/** The caption: the day, the place and the chips; before the details arrive, the rough date the tile knows. */
	function captionView() {
		const { detail, tile } = state;
		const can = { canOpenPerson: has("onPerson"), canName: has("onNameFaces"), canOpenTrip: has("onTrip"), canFilterPlace: has("onValue"), veiled: api.veiled(), cropUrl: (faceId) => faceCropUrl(faceId, 64) };
		const caption = detail
			? captionOf(takenOf(detail, tile), placeOf(detail), { title: headerTitle(detail), faces: detail.faces, trip: detail.trip, people: state.cards })
			: { title: "", day: tile?.roughDate?.short ?? "", time: "", place: null, region: "", named: [], unnamed: [], trip: null };
		return captionHtml(caption, can);
	}

	function html() {
		const { detail, tile } = state;
		if (!detail) {
			return state.failed
				? '<p class="pv-loading" role="alert">The details of this photo could not be loaded <button type="button" class="btn" data-act="retry">Try again</button></p>'
				: `<h2>${esc(tile?.roughDate?.short ?? "")}</h2><p class="pv-loading">Loading details…</p>`;
		}
		const copies = detail.fileCopies ?? [];
		const byId = new Map(copies.map((copy) => [copy.fileCopyId, copy]));
		const fileName = (id) => byId.get(id)?.fileName ?? "";
		const several = copies.length > 1;
		const canonicalId = detail.canonicalFileCopyId ?? null;
		const putBack = (field) => detail.intent?.values?.[field]?.putBackLogId ?? null;
		const taken = takenOf(detail, tile);
		const place = placeOf(detail);
		const head = heading(taken);
		const title = headerTitle(detail);
		const ownPlace = place.kind === "own" ? headlinePlace(place) : place.kind === "position" ? atPlaceLabel(place.atPlaces, place.place?.town) : "";
		const sourceKey = detail.values?.capturedAtRule ?? null;
		const editing = state.editing;

		const roughSort = (field) => (detail.intent?.values?.[field]?.setBy?.reason?.kind === "rough_sort" ? detail.intent.values[field].setBy.reason.sortName ?? "" : null);
		const undatedHint = !taken.known ? undatedAgeHint(detail, state.cards) : null;
		const datedAgeHint = taken.known ? detectDatedPhotoAgeHint(detail, state.cards) : null;
		const datedHint = datedAgeHint?.kind === "likely_wrong_date" ? datedAgeHint : null;
		const peopleAgeHint = datedAgeHint?.kind === "person_or_date" ? datedAgeHint : null;
		const capturedAt = taken.known
			? (taken.local ?? (taken.roughDate?.year
				? (taken.roughDate.month ? `${taken.roughDate.year}-${String(taken.roughDate.month).padStart(2, "0")}` : String(taken.roughDate.year))
				: null))
			: null;
		const takenCtx = { fileName, several, canonicalId, sourceKey, sort: roughSort("capture_time"), putBackId: putBack("capture_time"), canFindTime: has("onFindTime"), canTidyScans: has("onGo"), undatedHint, datedHint, why: WHY("captured_at") };
		const placeCtx = { fileName, several, canonicalId, from: detail.values?.sources?.location?.fileCopyId ?? null, putBackId: putBack("place"), why: WHY("latitude") };
		const named = (detail.faces?.people ?? [])
			.filter((person) => state.names.has(person.personId))
			.map((person) => {
				const card = state.cards.get(person.personId);
				const ownerFace = (detail.faces?.faces ?? []).find((entry) => entry.owner?.personId === person.personId)?.owner;
				return {
					personId: person.personId,
					name: state.names.get(person.personId),
					kind: card?.kind || ownerFace?.kind || "person",
					born: card?.born || ownerFace?.born || null,
					died: card?.died || ownerFace?.died || null,
				};
			});
		const stack = detail.stack;
		const stacked = api.isStackTile() && stack?.state === "stacked";
		const lines = stacked ? faceLines(detail.faces, stack.mainFaces ?? [], state.names) : [];
		const hasLocation = !!(detail.weather?.location || (place.position && !place.context) || detail.values?.latitude != null);
		const latitude = detail.weather?.location?.lat ?? place.position?.lat ?? detail.values?.latitude ?? null;
		const positions = state.cache.positions ?? otherPositions(detail, place.byYou);
		const canMap = has("onPlace");
		const formPlace = editing === "place" ? placeForm(positions, state.cache.placeNames ?? new Map(), { canMap }) : "";
		const formTaken = editing === "taken" ? takenForm(taken, state.cache.times ?? otherTimes(detail, taken), {
			shownDate: shownDay(taken),
			timesError: state.cache.timesError ?? "",
			ageGuide: state.cache.ageGuide ?? null,
			ageGuidePeopleData: state.cache.ageGuide?.open ? currentAgeGuidePeople() : null,
			canOpenPerson: has("onPerson"),
		}) : "";

		const unnamedList = detail.faces?.unnamed ?? [];
		const unnamed = unnamedList.length;
		const editableFaceCount = (detail.faces?.faces ?? []).filter((face) => Boolean(face.owner) || unnamedList.includes(face.faceId)).length;
		const stackCount = stacked ? api.stackCount() || stack.memberCount : 0;
		const historyTotal = state.history?.total ?? 0;
		// The rows of each section; then the line each shows while closed, worked out only for a closed one.
		const rows = {
			people: peopleRows(named, unnamed, { canOpenPerson: has("onPerson"), canName: has("onNameFaces"), faceCount: editableFaceCount, capturedAt, ageHint: peopleAgeHint }),
			when: takenRows(taken, takenCtx, { editing: editing === "taken", candidates: [], form: formTaken })
				+ placeRows(place, placeCtx, { editing: editing === "place", form: formPlace, canChange: canMap || positions.length > 0, canShowOnMap: has("onShowOnMap"), canFilter: has("onValue"), canSayWhat: has("onWhatPlace") && !detail.place?.atPlaces?.length })
				+ atRows(detail.place?.atPlaces, { canFilter: has("onValue") })
				+ journeyRows(detail.trip, detail.activity, { routePlace: place.source === "route", hasGps: !!detail.place?.ownPosition && place.source !== "route" }, { canOpenTrip: has("onTrip"), canOpenWorkout: has("onWorkout") }),
			stack: stacked ? stackRows(stack, lines, stackCount) : "",
			words: titleRows(detail, { editing: editing === "title" || editing === "caption" ? editing : "", forms: { title: editing === "title" ? textForm("title", textFormValue(detail, "title")) : "", caption: editing === "caption" ? textForm("caption", textFormValue(detail, "caption")) : "" } })
				+ keywordRow(detail, { adding: editing === "kw", canFilter: has("onValue"), form: keywordForm(), all: state.keywordsAll })
				+ foodRow(detail)
				+ textRow(detail)
				+ kindRow(detail),
			look: qualityRow(detail, { canFilter: has("onValue") }) + colorRows(detail.color),
			weather: weatherRows(detail.weather, taken, { hasLocation, latitude, canSettings: has("onSettings") }),
			camera: cameraRow(detail) + exposureRow(detail) + captureRow(detail) + videoRow(detail) + formatRow(detail) + originRow(detail) + sourceRow(detail, { canTidyScans: has("onGo") })
				+ filesRows(detail, { thumbUrl: (id) => engine.items.fileCopyThumbnailUrl(id, "small"), blurred: api.veiled(), notConnected: tile?.fileState === "not_connected" }),
			apple: appleRows(detail, { canFilter: has("onValue") }),
			sensitive: sensitiveRow(detail),
			export: exportRow(detail),
			history: historyRows(state.history?.entries, historyTotal, state.historyAll),
		};
		const lineOf = {
			people: () => peopleLine(named, unnamed),
			when: () => whenLine(taken, place, detail.trip, detail.activity),
			stack: () => stackLine(stack, stackCount),
			words: () => wordsLine(detail),
			look: () => lookLine(detail),
			weather: () => weatherLine(detail.weather, taken, { hasLocation }),
			camera: () => cameraLine(detail),
			apple: () => appleLine(detail),
			sensitive: () => sensitiveLine(detail),
			export: () => exportLine(detail),
			history: () => historyLine(historyTotal),
		};
		// A section without rows is left out.
		const sections = shownSections().filter((section) => rows[section.id]).map((section) => {
			const open = isOpen(section.id);
			return sectionHtml({ ...section, open, rows: rows[section.id], line: open ? "" : lineOf[section.id]() });
		});

		return (title ? `<p class="vtitle">${esc(title)}</p>` : "")
			+ `<h2>${esc(head.title)}</h2><div class="sub">${esc(joinDot([head.time, ownPlace]))}</div>`
			+ (has("onShowInTimeline") ? '<button type="button" class="linkbtn vtl" data-act="timeline">Show in timeline</button>' : "")
			+ sections.join("");
	}

	// ---------- sections ----------
	/** The sections in the viewer's order, without the hidden ones. */
	const shownSections = () => {
		const { order, hidden } = layout();
		return sectionsInOrder(order).filter((section) => !hidden.includes(section.id));
	};

	/** A section is open while its form is, else as the user left it on this photo, else as the layout starts it. */
	const isOpen = (id) => FORM_SECTION[state.editing] === id || (state.open.get(id) ?? layout().start === "open");

	/** Opens or closes a section; closing it closes the form open in it. */
	function toggleSection(id) {
		const open = !isOpen(id);
		state.open.set(id, open);
		if (!open && FORM_SECTION[state.editing] === id) {
			state.editing = "";
			state.cache = {};
		}
		render();
	}

	function retry() {
		state.failed = false;
		render();
		return readDetail();
	}

	// ---------- inline "Guide with age" inside Taken form ----------
	function syncAgeGuideLive(form) {
		const guide = state.cache.ageGuide;
		if (!form || !guide?.open || !state.detail) return;
		const peopleData = currentAgeGuidePeople();
		const person = guide.personId ? peopleData.allWithBirth.find((p) => p.id === guide.personId) ?? null : null;
		const est = person ? ageGuideEstimate(guide, person, { others: peopleData.inPhotoWithBirth }) : null;
		if (!est) return;
		const minVal = est.unit === "months" ? est.bounds.minMonths : est.bounds.minYears;
		const maxVal = est.unit === "months" ? est.bounds.maxMonths : est.bounds.maxYears;
		const rangeEl = form.querySelector('[data-age-guide="range"]');
		if (rangeEl && document.activeElement !== rangeEl) rangeEl.value = String(est.value);
		const numEl = form.querySelector('[data-age-guide="number"]');
		if (numEl && document.activeElement !== numEl) numEl.value = String(est.value);
		const unitEl = form.querySelector("[data-age-guide-unit]");
		if (unitEl) unitEl.textContent = est.unit === "months" ? "mo" : (est.value === 1 ? "yr" : "yrs");
		const decBtn = form.querySelector('[data-age-guide="step"][data-age-delta="-1"]');
		if (decBtn) decBtn.disabled = est.value <= minVal;
		const incBtn = form.querySelector('[data-age-guide="step"][data-age-delta="1"]');
		if (incBtn) incBtn.disabled = est.value >= maxVal;
		for (const pill of form.querySelectorAll('[data-age-guide="prec"]')) {
			const on = est.activePrecision === pill.dataset.agePrec;
			pill.classList.toggle("on", on);
			pill.setAttribute("aria-pressed", String(on));
		}
		const calcEl = form.querySelector("[data-age-guide-calc]");
		if (calcEl) calcEl.innerHTML = est.calcHtml;
		const crossEl = form.querySelector("[data-age-guide-cross]");
		if (crossEl) {
			if (est.crossChecks.length > 0) {
				crossEl.hidden = false;
				crossEl.innerHTML = `Also: ${est.crossChecks.map((c) => (c.warn ? `<span class="warn">${esc(c.text)}</span>` : esc(c.text))).join(", ")}`;
			} else {
				crossEl.hidden = true;
				crossEl.innerHTML = "";
			}
		}
		const applyBtn = form.querySelector('[data-age-guide="apply"]');
		if (applyBtn) {
			applyBtn.disabled = guide.saving || !est.spec;
			applyBtn.textContent = guide.saving ? "Saving…" : (est.spec ? `Use ${est.label}` : "Date out of range");
		}
	}

	async function applyAgeGuide() {
		const guide = state.cache.ageGuide;
		if (!guide?.open || guide.saving || !state.detail || !state.id) return;
		const peopleData = currentAgeGuidePeople();
		const person = guide.personId ? peopleData.allWithBirth.find((p) => p.id === guide.personId) ?? null : null;
		const est = person ? ageGuideEstimate(guide, person, { others: peopleData.inPhotoWithBirth }) : null;
		if (!est?.spec) return;
		const id = state.id;
		guide.saving = true;
		const applyBtn = aside.querySelector('[data-age-guide="apply"]');
		if (applyBtn) {
			applyBtn.disabled = true;
			applyBtn.textContent = "Saving…";
		}
		try {
			const answer = await engine.items.write(est.spec.command, { targets: [id], payload: est.spec.payload });
			api.wrote?.(answer.changeSetId);
			hooks.onStatus?.(`Date set to ${est.spec.label}.`, answer.changeSetId ? async () => {
				await engine.items.undo(answer.changeSetId);
				await api.changed({});
			} : null);
			actions.closePicker();
			state.editing = "";
			state.cache = {};
			render();
			await api.changed({});
		} catch (error) {
			if (state.cache.ageGuide === guide) {
				guide.saving = false;
				render();
			}
			hooks.onStatus?.(error?.message ?? "Action failed. Please try again.", null);
		}
	}

	function handleAgeGuideClick(e) {
		const el = e.target?.closest?.("[data-age-guide]");
		const kind = el?.dataset?.ageGuide;
		if (!kind || !state.detail || state.editing !== "taken") return false;
		if (kind === "person" || kind === "range" || kind === "number") return false;
		e.preventDefault();
		const taken = takenOf(state.detail, state.tile);
		const peopleData = currentAgeGuidePeople();
		if (kind === "toggle") {
			if (!state.cache.ageGuide) {
				state.cache = { ...state.cache, ageGuide: createAgeGuideState(state.detail, peopleData, taken, { open: true }) };
			} else {
				state.cache.ageGuide = { ...state.cache.ageGuide, open: !state.cache.ageGuide.open };
			}
			const opened = state.cache.ageGuide.open;
			if (opened && !libraryPeople) {
				const itemId = state.id;
				state.cache.ageGuide.libraryLoading = true;
				loadLibraryPeople().then(() => {
					if (state.id !== itemId || state.editing !== "taken" || !state.cache.ageGuide) return;
					state.cache.ageGuide = { ...state.cache.ageGuide, libraryLoading: false, libraryLoaded: true };
					if (state.cache.ageGuide.open) render();
				});
			}
			render();
			return true;
		}
		const guide = state.cache.ageGuide;
		if (!guide?.open) return true;
		const person = guide.personId ? peopleData.allWithBirth.find((p) => p.id === guide.personId) ?? null : null;
		if (kind === "unit") {
			state.cache.ageGuide = ageGuideSwitchUnit(guide, el.dataset.ageVal, person);
			render();
			return true;
		}
		if (kind === "step") {
			state.cache.ageGuide = ageGuideStep(guide, Number(el.dataset.ageDelta) || 0, person);
			render();
			return true;
		}
		if (kind === "prec") {
			const prec = el.dataset.agePrec;
			if (prec) {
				state.cache.ageGuide = guide.unit === "months"
					? { ...guide, babyPrecision: prec }
					: { ...guide, yearPrecision: prec };
				render();
			}
			return true;
		}
		if (kind === "apply") {
			void applyAgeGuide();
			return true;
		}
		return false;
	}

	function handleAgeGuideInput(e) {
		const kind = e.target?.dataset?.ageGuide;
		if ((kind !== "range" && kind !== "number") || !state.cache.ageGuide?.open || !state.detail) return false;
		const guide = state.cache.ageGuide;
		const peopleData = currentAgeGuidePeople();
		const person = guide.personId ? peopleData.allWithBirth.find((p) => p.id === guide.personId) ?? null : null;
		const bounds = ageGuideBounds(person);
		if (!bounds) return true;
		const raw = String(e.target.value ?? "").trim();
		if (raw === "") return true;
		const parsed = Number(raw);
		if (!Number.isFinite(parsed)) return true;
		const min = guide.unit === "months" ? bounds.minMonths : bounds.minYears;
		const max = guide.unit === "months" ? bounds.maxMonths : bounds.maxYears;
		const clamped = Math.max(min, Math.min(max, Math.round(parsed)));
		guide.value = clamped;
		if (guide.unit === "months") guide.lastMonths = clamped;
		else guide.lastYears = clamped;
		syncAgeGuideLive(e.target.closest?.('form[data-form="taken"]'));
		return true;
	}

	function handleAgeGuideChange(e) {
		const kind = e.target?.dataset?.ageGuide;
		if (!kind || !state.cache.ageGuide?.open || !state.detail) return false;
		if (kind === "person") {
			const taken = takenOf(state.detail, state.tile);
			state.cache.ageGuide = ageGuideSelectPerson(state.cache.ageGuide, e.target.value || null, currentAgeGuidePeople(), taken);
			render();
			return true;
		}
		if (kind === "number" || kind === "range") {
			const guide = state.cache.ageGuide;
			const peopleData = currentAgeGuidePeople();
			const person = guide.personId ? peopleData.allWithBirth.find((p) => p.id === guide.personId) ?? null : null;
			const bounds = ageGuideBounds(person);
			if (bounds) {
				const min = guide.unit === "months" ? bounds.minMonths : bounds.minYears;
				const max = guide.unit === "months" ? bounds.maxMonths : bounds.maxYears;
				const parsed = Number(e.target.value);
				const clamped = Number.isFinite(parsed) && String(e.target.value).trim() !== ""
					? Math.max(min, Math.min(max, Math.round(parsed)))
					: guide.value;
				guide.value = clamped;
				if (guide.unit === "months") guide.lastMonths = clamped;
				else guide.lastYears = clamped;
				e.target.value = String(clamped);
				syncAgeGuideLive(e.target.closest?.('form[data-form="taken"]'));
			}
			return true;
		}
		return false;
	}

	const surfaces = [api.caption, ...(api.surfaces ?? [])].filter(Boolean);
	const actions = createActions({
		aside,
		surfaces: [aside, ...surfaces],
		hooks,
		has,
		api,
		state,
		render,
		refresh: (what) => api.changed(what ?? {}),
		reloadHistory: loadAllHistory,
		toggleSection,
		retry,
	});
	aside.addEventListener("click", (e) => {
		if (handleAgeGuideClick(e)) return;
		return actions.click(e);
	});
	for (const el of surfaces) el.addEventListener("click", actions.click);
	aside.addEventListener("submit", (e) => {
		if (document.activeElement?.dataset?.ageGuide === "number") {
			e.preventDefault();
			void applyAgeGuide();
			return;
		}
		return actions.submit(e);
	});
	aside.addEventListener("input", (e) => {
		if (handleAgeGuideInput(e)) return;
		return actions.input(e);
	});
	aside.addEventListener("change", (e) => {
		if (handleAgeGuideChange(e)) return;
		return actions.change(e);
	});
	// A section moves by its grip, or by its heading once the press has moved; hidden sections keep their places.
	const reorder = attachReorder(aside, {
		item: ".pv-sec",
		grip: "[data-sgrip]",
		head: ".pv-secbtn",
		keyOf: (section) => section.dataset.sec,
		onMove(key, to, how) {
			const shown = [...aside.querySelectorAll(".pv-sec")].map((section) => section.dataset.sec);
			const label = SECTIONS.find((section) => section.id === key)?.label ?? key;
			api.setOrder?.(moveKey(sectionsInOrder(layout().order).map((section) => section.id), key, to, shown), how === "drag" ? "" : `${label} moved ${how}`);
			render();
		},
		onEnd: () => held && render(),
	});

	return {
		/**
		 * Starts reading the detail of a photo the view may move to next, with its picture, unless it is read already.
		 * `stacked`: whether the photo shows on a stack tile.
		 */
		readAhead(id, { stacked }) {
			if (known(id, stacked)) return;
			stop(aheads.get(id));
			aheads.set(id, startRead(id, stacked));
		},
		/** The reads ahead of the photos the view may no longer move to next stop. */
		keepAhead(ids) {
			for (const [id, read] of aheads) {
				if (ids.includes(id)) continue;
				stop(read);
				aheads.delete(id);
			}
		},
		/**
		 * The detail of the photo the view moves to, while its picture is readied, so it shows with its caption in the
		 * same frame: the read ahead of it, or one started now. The read of a photo the view moved to and then passed
		 * goes back among the reads ahead.
		 * @returns {{ done: Promise<boolean> }}  `done` resolves when the read has answered
		 */
		ahead(id, { stacked }) {
			const read = known(id, stacked) ?? startRead(id, stacked);
			if (upcoming && upcoming !== read) {
				if (aheads.has(upcoming.id)) stop(upcoming);
				else aheads.set(upcoming.id, upcoming);
			}
			if (aheads.get(id) === read) aheads.delete(id);
			upcoming = read === reading ? null : read;
			return read;
		},
		/**
		 * The engine told of a change to these photos and these people, or to anything with null: what was read of the
		 * photos it may concern is read again when they show. A read still on its way may concern any person.
		 */
		outdated(change) {
			if (change === null || change.personIds.length > 0) libraryPeople = null;
			const concerns = (read) => change === null || change.ids.includes(read.id) || (change.personIds.length > 0 && (!read.answer || peopleOf(read.answer).some((personId) => change.personIds.includes(personId))));
			for (const read of [reading, upcoming, ...aheads.values()]) if (read && concerns(read)) read.stale = true;
		},
		/**
		 * Another photo (or frame) shows: nothing is being edited any more, and its sections start as the layout says.
		 * `read`: the read started ahead for it; when it has answered, the photo shows with its details at once. One the
		 * engine has told of a change to since is read again, in place.
		 */
		show(id, tile, read = null) {
			state.id = id;
			state.tile = tile;
			state.detail = null;
			state.failed = false;
			state.editing = "";
			state.cache = {};
			state.history = null;
			state.historyAll = false;
			state.keywordsAll = false;
			state.open.clear();
			actions.closePicker();
			const ready = fits(read, id) ? read : null;
			const answer = ready?.answer;
			const resolved = answer?.listing?.minnexItemId;
			const again = () => (ready?.stale && state.id === id && reading === ready ? readDetail({ quiet: true }) : undefined);
			if (answer && answer.state !== "deleted" && (!resolved || resolved === id)) {
				const my = ++state.request;
				adopt(ready);
				settle(ready, my, false);
				state.reading = Promise.resolve(again());
				return state.reading;
			}
			render();
			return readDetail({ read: ready }).then(again);
		},
		/** The detail changed on the engine's side: read again and draw in place. */
		refresh: () => readDetail({ quiet: true }),
		/**
		 * The photo shown is now shown from another tile (a stack, or on its own): only what that changes is read. The
		 * detail is read again only when it has to carry the stack; a stack above bursts is read apart.
		 */
		restack() {
			const level = api.stackLevel?.() ?? "bursts";
			const stacked = api.isStackTile();
			const above = level !== "bursts" && level !== "photos";
			// The detail read for the photo on its tile before is not kept for its coming back on that tile.
			if (reading && (reading.stacked !== stacked || reading.level !== level)) reading.changed = true;
			if (state.withStack !== (stacked && !above)) return readDetail({ quiet: true });
			if (!stacked) {
				state.stackRead = null;
				state.levelStack = null;
				if (state.detail?.stack) {
					delete state.detail.stack;
					render();
					api.detailChanged(state.detail);
				}
			} else if (above) {
				const read = engine.items.stackAt(state.id, level);
				read.catch(() => {});
				state.stackRead = read;
				return applyLevelStack(read, state.request);
			}
			return Promise.resolve();
		},
		retry,
		setTile(tile) {
			state.tile = tile;
		},
		get detail() {
			return state.detail;
		},
		get id() {
			return state.id;
		},
		hasForm: () => state.editing !== "",
		/** Esc: an open form cancels. Returns whether one was open. */
		cancelForm() {
			if (state.editing === "") return false;
			actions.closePicker();
			state.editing = "";
			state.cache = {};
			render();
			return true;
		},
		render,
		destroy() {
			for (const read of [reading, upcoming, ...aheads.values()]) stop(read);
			aheads.clear();
			actions.closePicker();
			actions.destroy();
		},
	};
}
