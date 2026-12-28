// What the buttons of the details do, and those of the caption, the film strip's label and the toolbar: open a form
// in its row, write a change as user intent (each with an undo in the status line), put a change back, and take the
// user to where a value leads. A change refreshes only the details, in place.
import { engine } from "../engine/index.mjs";
import { openPhotoDateModal } from "../tidy/photo-date-modal.mjs";
import { roughSortFocusPath } from "../tidy/room-parts.mjs";
import { esc } from "../ui/format.mjs";
import { createDayPicker, parseDay } from "./daypick.mjs";
import { openCompare } from "./compare.mjs";
import { openProvenance } from "./provenance.mjs";
import { keywordsOf } from "./rows-about.mjs";
import { otherPositions, placeOf } from "./rows-place.mjs";
import { mergeCandidateTimes, otherTimes, takenOf, takenValue } from "./rows-taken.mjs";
import { coordinatesText, roughLabel, whenText } from "./words.mjs";

const SENSITIVE = {
	sensitive: ["Marked sensitive.", "setSensitivity"],
	not: ["Marked not sensitive.", "setSensitivity"],
	restore: ["Reset to automatic detection.", "clearSensitivity"],
};

/** The words a keyword may be typed as: the open tag vocabulary, asked for once, as soon as the keyword form opens. */
let vocabulary = null;
const tagWords = () => {
	vocabulary ??= engine.library.dimensions(["ai"]).then((answer) => (answer.dimensions?.find((d) => d.key === "ai")?.nodes ?? []).filter((node) => node.parentId === "ai:tag").map((node) => node.label)).catch(() => {
		vocabulary = null;
		return [];
	});
	return vocabulary;
};

/**
 * @param {object} host  what the details offer their buttons; `surfaces` are the elements whose buttons they serve
 * @returns the handlers of the details
 */
export function createActions(host) {
	const { aside, hooks, has, api, state } = host;
	const picker = createDayPicker();
	let takenCandidatesAbort = null;
	let activeDateModal = null;
	let dateModalSeq = 0;
	const closeDateModal = ({ restoreFocus = false } = {}) => {
		dateModalSeq += 1;
		activeDateModal?.close({ restoreFocus });
		activeDateModal = null;
	};
	const abortTakenCandidates = () => {
		takenCandidatesAbort?.abort();
		takenCandidatesAbort = null;
	};
	const say = (message, undo = null, options = undefined) => hooks.onStatus?.(message, undo, options);
	const fail = (error) => say(error?.message ?? "Action failed. Please try again.");
	/** Leaving for another page: the photo view goes first, and the hook takes over. */
	const leave = (name, ...args) => {
		if (has(name)) api.leave(() => hooks[name](...args));
	};

	async function run(command, targets, payload, message, { picture = false, statusOptions = undefined } = {}) {
		// A change to the photo's picture (a turn) has it read again, and so has its undo, wherever the view is by then.
		const redraw = picture ? { picture: true, id: targets[0] } : {};
		try {
			const answer = await engine.items.write(command, { targets, payload });
			api.wrote?.(answer.changeSetId);
			say(message, answer.changeSetId ? async () => {
				await engine.items.undo(answer.changeSetId);
				await host.refresh(redraw);
			} : null, statusOptions);
			// The form that took the answer closes at once; the keyword form stays for the next word.
			if (state.editing !== "kw") {
				abortTakenCandidates();
				state.editing = "";
				state.cache = {};
			}
			host.render();
			await host.refresh(redraw);
			return answer;
		} catch (error) {
			fail(error);
			return null;
		}
	}

	function openForm(name) {
		const detail = state.detail;
		if (!detail) return;
		abortTakenCandidates();
		if (name === "place") {
			const positions = otherPositions(detail, placeOf(detail).byYou);
			if (!positions.length) {
				// Nothing else in the files to choose from: the map is the way.
				if (has("onPlace")) Promise.resolve(hooks.onPlace(state.id)).finally(() => host.refresh());
				return;
			}
			state.cache = { positions, placeNames: new Map() };
			for (const copy of positions) {
				engine.geodata.name(copy.gps.latitude, copy.gps.longitude).then((answer) => {
					if (state.editing !== "place" || !answer?.place?.name || answer.place.unnamed) return;
					state.cache.placeNames.set(copy.fileCopyId, answer.place.name);
					host.render();
				}).catch(() => {});
			}
		} else if (name === "taken") {
			const taken = takenOf(detail, state.tile);
			const baseTimes = otherTimes(detail, taken);
			state.cache = { times: baseTimes };
			const fileCopyId = detail.values?.sources?.capturedAt?.fileCopyId ?? detail.canonicalFileCopyId ?? detail.fileCopies?.[0]?.fileCopyId ?? null;
			if (fileCopyId) {
				const controller = new AbortController();
				takenCandidatesAbort = controller;
				const itemId = state.id;
				const multiCopy = (detail.fileCopies?.length ?? 0) > 1;
				engine.items.provenance(fileCopyId, "captured_at", {
					include: "candidates",
					minnexItemId: multiCopy ? itemId : undefined,
					signal: controller.signal,
				}).then((answer) => {
					if (controller.signal.aborted || state.editing !== "taken" || state.id !== itemId) return;
					const merged = mergeCandidateTimes(baseTimes, answer?.candidates ?? [], taken);
					if (merged.length > baseTimes.length || state.cache.timesError) {
						state.cache = { ...state.cache, times: merged, timesError: "" };
						host.render();
					}
				}).catch((error) => {
					if (error?.name === "AbortError" || controller.signal.aborted || state.editing !== "taken" || state.id !== itemId) return;
					state.cache = { ...state.cache, timesError: "Other times in its files could not be loaded." };
					host.render();
				});
			}
		} else if (name === "kw") {
			// The vocabulary is large: it downloads while the user thinks of a word, not on the first key.
			tagWords();
		}
		state.editing = name;
		host.render();
		aside.querySelector("form[data-form] input:not([type=checkbox]):not([disabled]), form[data-form] textarea")?.focus({ preventScroll: true });
	}

	function closeForm() {
		abortTakenCandidates();
		state.editing = "";
		state.cache = {};
		host.render();
	}

	function why(field) {
		const detail = state.detail;
		const values = detail.values ?? {};
		const canonical = detail.canonicalFileCopyId;
		let what;
		if (field === "captured_at") {
			const taken = takenOf(detail, state.tile);
			const record = detail.intent?.values?.capture_time;
			const effective = values.effective?.capturedAt ?? null;
			what = {
				label: "Taken",
				value: takenValue(taken),
				field,
				fileCopyId: values.sources?.capturedAt?.fileCopyId ?? canonical,
				setBy: record?.setBy ?? null,
				merged: values.capturedAt ? whenText(values.capturedAt, values.capturedAtPrecision === "datetime") : "",
				minnexItemId: state.id,
				multiCopy: (detail.fileCopies?.length ?? 0) > 1,
				currentEffective: { local: taken.local, precision: taken.precision, dateOnly: taken.dateOnly, roughDate: effective?.roughDate ?? null },
				onApplied: async (answer, message) => {
					api.wrote?.(answer.changeSetId);
					say(message, answer.changeSetId ? async () => {
						await engine.items.undo(answer.changeSetId);
						await host.refresh();
					} : null);
					await host.refresh();
				},
			};
		} else {
			const place = placeOf(detail);
			const record = detail.intent?.values?.place;
			what = {
				label: "Place",
				value: place.name,
				field,
				fileCopyId: values.sources?.location?.fileCopyId ?? canonical,
				setBy: record?.setBy ?? null,
				merged: values.latitude != null ? coordinatesText(values.latitude, values.longitude) : "",
				minnexItemId: state.id,
				multiCopy: (detail.fileCopies?.length ?? 0) > 1,
			};
		}
		what.fileName = (detail.fileCopies ?? []).find((copy) => copy.fileCopyId === what.fileCopyId)?.fileName ?? "";
		openProvenance(what);
	}

	async function handle(act, arg, triggerEl = null) {
		const detail = state.detail;
		const id = state.id;
		switch (act) {
			case "retry": return host.retry?.();
			case "edit": return openForm(arg);
			case "ageguide": {
				if (!detail || !id) return undefined;
				closeDateModal({ restoreFocus: false });
				const mySeq = ++dateModalSeq;
				const opened = await openPhotoDateModal({
					detail,
					tile: state.tile,
					cards: state.cards,
					engine,
					opener: triggerEl,
					onStatus: (message, undo, options) => say(message, undo, options),
					onSaved: async () => {
						abortTakenCandidates();
						state.editing = "";
						state.cache = {};
						host.render();
						await host.refresh({});
					},
					onChanged: async (what) => {
						await host.refresh(what ?? {});
					},
				});
				if (mySeq !== dateModalSeq) {
					opened?.close({ restoreFocus: false });
					return undefined;
				}
				activeDateModal = opened;
				return opened;
			}
			case "cancel": return closeForm();
			case "putback": {
				try {
					const answer = await engine.items.putBack(arg);
					api.wrote?.(answer.changeSetId);
					say("Reverted.", answer.changeSetId ? async () => {
						await engine.items.undo(answer.changeSetId);
						await host.refresh({ picture: true });
					} : null);
					await host.refresh({ picture: true });
				} catch (error) {
					fail(error);
				}
				return undefined;
			}
			case "notcopy": return run("rejectCopyTime", [id], {}, "Time from a look-alike copy removed.");
			case "findtime": return leave("onFindTime", id);
			case "nothere": return run("rejectInferredPlace", [id], {}, "Place removed.");
			case "usetime": {
				const pick = (state.cache.times ?? []).find((time) => (time.key ?? time.fileCopyId) === arg);
				if (!pick) return undefined;
				if (pick.precision === "month") {
					const label = roughLabel({ precision: "month", year: pick.year, month: pick.month });
					return run("setRoughDate", [id], { precision: "month", year: pick.year, month: pick.month }, `Date set to ${label}.`);
				}
				if (pick.precision === "year") {
					return run("setRoughDate", [id], { precision: "year", year: pick.year }, `Date set to ${pick.year}.`);
				}
				if (pick.dateOnly) {
					return run("setCaptureDate", [id], { date: pick.local.slice(0, 10) }, `Date set to ${whenText(pick.local, false)}.`);
				}
				const payload = pick.fileCopyId ? { at: pick.local.slice(0, 19), from: pick.fileCopyId } : { at: pick.local.slice(0, 19) };
				return run("setCaptureTime", [id], payload, `Date set to ${whenText(pick.local, true)}.`);
			}
			case "usegps": {
				const copy = (detail.fileCopies ?? []).find((item) => item.fileCopyId === arg);
				return copy?.gps ? run("setPlace", [id], { location: { lat: copy.gps.latitude, lon: copy.gps.longitude }, fromFileCopyId: arg }, "Place set.") : undefined;
			}
			case "pickmap":
				closeForm();
				if (has("onPlace")) Promise.resolve(hooks.onPlace(id)).finally(() => host.refresh());
				return undefined;
			case "showmap": return has("onShowOnMap") ? hooks.onShowOnMap(id) : undefined;
			case "whatplace": {
				const place = placeOf(detail);
				if (!has("onWhatPlace") || !place.position) return undefined;
				const personIds = (detail.faces?.people ?? []).map((person) => person.personId).filter((personId) => state.names.has(personId));
				return hooks.onWhatPlace({
					lat: place.position.lat,
					lon: place.position.lon,
					name: place.address || place.name,
					address: place.address || "",
					featureName: place.feature?.name ?? "",
					local: place.place?.local ?? "",
					town: place.place?.town ?? "",
					country: place.place?.country ?? "",
					placeName: place.name || "",
					placeHow: place.placeHow || "",
					personIds,
					picture: state.tile?.thumbnailUrl,
					saved: () => host.refresh(),
				});
			}
			case "turn": return run("turn", [id], { quarterTurns: Number(arg) }, Number(arg) < 0 ? "Turned left." : "Turned right.", { picture: true });
			case "sensitive": return sensitive(arg);
			case "leaveout": return run("leaveOut", [id], {}, "Excluded from library.");
			case "keepin": return run("keepIn", [id], {}, "Included in library.");
			case "markscan": {
				const statusOptions = {
					durationMs: 12_000,
					seconds: 12,
					...(has("onGo") ? {
						action: {
							label: "Open in Tidy →",
							onClick: () => leave("onGo", roughSortFocusPath([id])),
						},
					} : {}),
				};
				return run("markScan", [id], {}, "Sent to Rough sort.", { statusOptions });
			}
			case "notscan": return run("markNotScan", [id], {}, "Marked as not a scan.");
			case "unmarkscan": return run("unmarkScan", [id], {}, detail?.intent?.values?.scan_rejection ? "Reset scan status to automatic." : "Removed from Rough sort.");
			case "tidyscans": return leave("onGo", roughSortFocusPath([id]));
			case "kwremove": return run("removeKeyword", [id], { word: arg }, `Keyword “${arg}” removed.`);
			case "kwnot": return run("rejectAiKeyword", [id], { label: arg }, `Keyword “${arg}” taken away.`);
			case "restorekw": return run("restoreAiKeywords", [id], {}, "Keywords reverted.");
			case "usekw": return addKeyword(arg);
			case "cover": return run("chooseStackCover", [id], detail.stack?.level && detail.stack.level !== "bursts" ? { level: detail.stack.level } : {}, "Put on top of its stack.");
			case "uncover": return run("clearStackCover", [detail.stack.stackId], {}, "Reset stack cover to automatic.");
			case "compare":
				openCompare({ id, detail, veiled: api.veiled, hooks, api });
				return undefined;
			case "morekw":
			case "lesskw":
				state.keywordsAll = act === "morekw";
				return host.render();
			case "morehistory":
				state.historyAll = true;
				await host.reloadHistory(detail);
				return host.render();
			case "section": return host.toggleSection(arg);
			case "person": return leave("onPerson", arg);
			case "nameFaces": return hooks.onNameFaces?.(id, { onChange: () => host.refresh() });
			case "trip": return leave("onTrip", arg);
			case "workout": return leave("onWorkout", arg);
			case "weathersettings": return leave("onSettings", "weather");
			case "timeline": return leave("onShowInTimeline", id);
			// A rough place names its own row of the Places filter.
			case "filterplace": return leave("onValue", "place", arg || `place:${detail.place?.place?.id}`);
			case "filterhome": return leave("onValue", "home", arg, { only: true });
			case "filterai": return leave("onValue", arg.startsWith("quality:") ? "quality" : "ai", arg);
			// A value that names its own filter: "dimension|node".
			case "filtervalue": {
				const at = arg.indexOf("|");
				return leave("onValue", arg.slice(0, at), arg.slice(at + 1));
			}
			case "colour": {
				const cluster = (detail.color?.palette ?? []).find((item) => item.hex === arg);
				return leave("onColour", cluster?.lab ?? null, arg);
			}
			case "why": return why(arg);
			default: return undefined;
		}
	}

	async function sensitive(key) {
		const [message, command] = SENSITIVE[key];
		const before = state.detail?.ai?.sensitive?.outOfSight === true;
		api.sensitivityChosen?.(state.id);
		if (key === "sensitive") api.forgetReveal(state.id);
		const answer = await run(command, [state.id], command === "setSensitivity" ? { state: key } : {}, message);
		if (!answer) return;
		// A photo the choice took out of the results closes the view, and no other photo opens by itself.
		const after = state.detail?.ai?.sensitive?.outOfSight === true;
		if (after && !before) api.close();
	}

	async function addKeyword(word) {
		const text = String(word ?? "").trim();
		if (!text) return;
		const known = keywordsOf(state.detail).own.some((own) => own.toLowerCase() === text.toLowerCase());
		const field = aside.querySelector("[data-pvkw]");
		if (!known) await run("addKeyword", [state.id], { word: text }, `Keyword “${text}” added.`);
		const input = aside.querySelector("[data-pvkw]") ?? field;
		if (input) {
			input.value = "";
			input.focus({ preventScroll: true });
			const list = aside.querySelector("[data-sugg]");
			if (list) list.hidden = true;
		}
	}

	return {
		click(e) {
			const el = e.target.closest("[data-act]");
			if (!el || !host.surfaces.some((surface) => surface.contains(el))) return;
			e.preventDefault();
			handle(el.dataset.act, el.dataset.arg, el).catch(fail);
		},
		async submit(e) {
			const form = e.target.closest("[data-form]");
			if (!form) return;
			e.preventDefault();
			const id = state.id;
			const kind = form.dataset.form;
			if (kind === "taken") {
				const date = parseDay(form.elements.d.value);
				if (!date || date.length !== 10) return;
				const only = form.elements.only.checked || !form.elements.h.value;
				if (only) return void (await run("setCaptureDate", [id], { date }, `Date set to ${whenText(date, false)}.`));
				const time = form.elements.h.value;
				const at = `${date}T${time.length === 5 ? `${time}:00` : time.slice(0, 8)}`;
				await run("setCaptureTime", [id], { at }, `Date set to ${whenText(at, true)}.`);
			} else if (kind === "title" || kind === "caption") {
				const text = form.elements.v.value.trim();
				await run(kind === "title" ? "setTitle" : "setCaption", [id], { text }, text ? `${kind === "title" ? "Title" : "Caption"} saved.` : `${kind === "title" ? "Title" : "Caption"} cleared.`);
			} else if (kind === "kw") await addKeyword(form.elements.kw.value);
		},
		async input(e) {
			const form = e.target.closest("[data-form]");
			if (!form) return;
			if (e.target.matches("[data-pvdate]")) formChanged(form);
			if (!e.target.matches("[data-pvkw]")) return;
			const typed = e.target.value.trim().toLowerCase();
			const list = form.querySelector("[data-sugg]");
			if (typed.length < 2) {
				list.hidden = true;
				return;
			}
			const words = (await tagWords()).filter((word) => word.toLowerCase().startsWith(typed)).slice(0, 8);
			if (e.target.value.trim().toLowerCase() !== typed) return;
			list.innerHTML = words.map((word) => `<button type="button" data-act="usekw" data-arg="${esc(word)}">${esc(word)}</button>`).join("");
			list.hidden = words.length === 0;
		},
		change(e) {
			const form = e.target.closest('[data-form="taken"]');
			if (!form || e.target.name !== "only") return;
			form.elements.h.disabled = e.target.checked;
			if (!e.target.checked && !form.elements.h.value) form.elements.h.focus({ preventScroll: true });
		},
		formChanged,
		closePicker: () => {
			abortTakenCandidates();
			closeDateModal({ restoreFocus: false });
			picker.close(false);
		},
		destroy: () => {
			abortTakenCandidates();
			closeDateModal({ restoreFocus: false });
			picker.destroy();
		},
	};

	function formChanged(form) {
		if (form.dataset.form !== "taken") return;
		const date = parseDay(form.elements.d.value);
		form.querySelector('[type="submit"]').disabled = !(date && date.length === 10);
	}
}
