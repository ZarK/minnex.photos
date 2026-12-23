// About, places: Unified color-coded interactive Life Timeline (desktop horizontal Gantt + dedicated
// mobile vertical timeline), deterministic overlap & death-conflict tips, inline month quick-edit drawer,
// direct edge dragging with Undo, household suggestions, and workplaces.
import { dayShown, installDayPicker } from "../ui/day-picker.mjs";
import { esc } from "../ui/format.mjs";
import { sentence, yearsSpan } from "./family-model.mjs";
import { monthWord } from "./home-room.mjs";
import { openHomeSheet } from "./home-sheet.mjs";
import { createHouseholds, stayFromSuggestion } from "./households.mjs";
import {
	buildLifeTimeline,
	diedMonthEnd,
	monthFromIndex,
	monthIndex,
	validateLifespanPeriod,
} from "./life-timeline.mjs";
import { layoutLifeline } from "./lifeline.mjs";
import { HOME_KINDS, monthSpanText, parseMonth, periodEnd, periodStart, WORK_TYPES } from "./model.mjs";
import { monthInputHtml, readMonth } from "./period-fields.mjs";
import { openWorkSheet } from "./work-sheet.mjs";

const KIND_WORD = Object.fromEntries(HOME_KINDS.concat([["work", "Work"], ["school", "School"]]));
let nextStayUid = 0;

/**
 * @param {object} shared  what the tabs of a person's page share (see person-page.mjs)
 */
export function createPlaces(shared) {
	const { env } = shared;
	const { people, index, context } = env;
	const el = document.createElement("div");
	el.className = "pp-places-about";
	let suggestions = [];
	let suggestFor = null;
	/** Currently expanded inline quick-edit drawer state, keyed to one physical home. */
	let quickEdit = null;
	/** Last built timeline model for pointer drag calculations. */
	let currentModel = null;
	/** Active pointer drag session. */
	let drag = null;
	const households = createHouseholds(people);

	const nameOf = (id) => (index.get(id)?.isMe ? "you" : index.get(id)?.shortName || index.get(id)?.name || "someone");
	const who = () => ({ me: index.all().find((person) => person.isMe)?.id ?? null, name: (id) => index.get(id)?.shortName || index.get(id)?.name || "Someone", sex: (id) => index.get(id)?.sex ?? null });
	const period = (from, to) => monthSpanText(from, to);

	function openQuickEdit(person, homeId) {
		if (quickEdit?.homeId === homeId) {
			quickEdit = null;
			render();
			return;
		}
		const home = (person.homes ?? []).find((entry) => entry.id === homeId);
		if (!home) return;
		const stays = (home.stays ?? [])
			.filter((stay) => stay.personId === person.id)
			.sort((a, b) => (a.from ?? "0").localeCompare(b.from ?? "0"))
			.map((stay) => ({
				uid: `qe_${++nextStayUid}`,
				stayId: stay.id,
				from: stay.from ?? "",
				to: stay.to ?? "",
				still: !stay.to && !person.died,
			}));
		quickEdit = {
			homeId,
			stays,
			removedStayIds: [],
			error: "",
		};
		render();
		const isMobile = typeof window !== "undefined" && typeof window.matchMedia === "function" && window.matchMedia("(max-width: 40rem)").matches;
		(el.querySelector(isMobile ? ".pp-tl-mob .pp-tl-drawer input" : ".pp-tl .pp-tl-drawer input") ?? el.querySelector(".pp-tl-drawer input"))?.focus();
	}

	function deathTipHtml(conflicts, person) {
		if (!conflicts) return "";
		const fixableCount = conflicts.fixableHomes.length + conflicts.fixableWorks.length;
		const afterCount = conflicts.afterDeathHomes.length + conflicts.afterDeathWorks.length;
		const parts = [];
		if (fixableCount > 0) {
			parts.push(`${fixableCount} ${fixableCount === 1 ? "stay extends" : "stays extend"} past ${conflicts.diedLabel} or ${fixableCount === 1 ? "has" : "have"} no end date.`);
		}
		if (afterCount > 0) {
			parts.push(`${afterCount} ${afterCount === 1 ? "stay starts" : "stays start"} after ${conflicts.diedLabel} and needs manual date editing.`);
		}
		const firstEditHome = conflicts.fixableHomes[0]?.homeId ?? conflicts.afterDeathHomes[0]?.homeId ?? null;
		const firstEditWork = conflicts.fixableWorks[0]?.workplaceId ?? conflicts.afterDeathWorks[0]?.workplaceId ?? null;
		return `<div class="pp-tip pp-tip-death" role="region" aria-label="Lifespan date check">`
			+ `<div class="pp-tip-body"><strong>Dates past ${esc(conflicts.diedLabel)}</strong><p>${esc(parts.join(" "))}</p></div>`
			+ `<div class="pp-tip-acts">`
			+ (fixableCount > 0 ? `<button type="button" class="btn primary" data-shorten-death>Shorten to ${esc(conflicts.diedLabel)}</button>` : "")
			+ (firstEditHome ? `<button type="button" class="btn" data-quick-edit="${esc(firstEditHome)}">Edit dates</button>`
				: firstEditWork ? `<button type="button" class="btn" data-edit-work="${esc(firstEditWork)}">Edit dates</button>` : "")
			+ `</div></div>`;
	}

	function overlapTipHtml(overlaps) {
		if (!overlaps.length) return "";
		const first = overlaps[0];
		const range = first.overlapEnd ? monthSpanText(first.overlapStart, first.overlapEnd) : `from ${monthWord(first.overlapStart)}`;
		return `<div class="pp-tip pp-tip-overlap" role="region" aria-label="Overlapping homes">`
			+ `<div class="pp-tip-body"><strong>Overlapping homes</strong>`
			+ `<p>${esc(first.earlier.label)} and ${esc(first.later.label)} overlap (${esc(range)}).</p></div>`
			+ `<div class="pp-tip-acts">`
			+ (first.suggestedEnd ? `<button type="button" class="btn primary" data-resolve-overlap="0">End ${esc(first.earlier.label)} in ${esc(first.suggestedEndLabel)}</button>` : "")
			+ `<button type="button" class="btn" data-quick-edit="${esc(first.earlier.homeId)}">Edit dates</button>`
			+ `</div></div>`;
	}

	function quickEditDrawerHtml(person, home) {
		if (!quickEdit || quickEdit.homeId !== home.id) return "";
		installDayPicker();
		const diedEnd = diedMonthEnd(person.died);
		const rowsHtml = quickEdit.stays.map((stay, idx) => {
			const trailing = diedEnd
				? `<button type="button" class="linkbtn pp-until-died" data-qe-until="${esc(stay.uid)}" data-until-month="${esc(diedEnd)}">Until ${esc(monthWord(diedEnd))}</button>`
				: `<label class="pp-chk"><input type="checkbox" data-qe-still="${esc(stay.uid)}" ${stay.still ? "checked" : ""}>Still there</label>`;
			const canDrop = quickEdit.stays.length > 1;
			const stayName = canDrop ? `Stay ${idx + 1}` : (home.label || "this place");
			const fromLabel = canDrop ? `Stay ${idx + 1} from month` : `From month for ${stayName}`;
			const toLabel = canDrop ? `Stay ${idx + 1} to month` : `To month for ${stayName}`;
			return `<div class="pp-tl-qe-row" data-qe-uid="${esc(stay.uid)}">`
				+ `<span class="pp-fl">${canDrop ? `Stay ${idx + 1}` : "Dates"}</span>`
				+ monthInputHtml(stay.from, fromLabel, `data-qe-field="from" data-qe-uid="${esc(stay.uid)}"`)
				+ `<span class="pp-tl-qe-to">to</span>`
				+ monthInputHtml(stay.to, toLabel, `data-qe-field="to" data-qe-uid="${esc(stay.uid)}"`)
				+ trailing
				+ (canDrop ? `<button type="button" class="pp-del" data-qe-drop="${esc(stay.uid)}" aria-label="Remove stay ${idx + 1}" title="Remove stay ${idx + 1}">×</button>` : "")
				+ `</div>`;
		}).join("");
		return `<div class="pp-tl-drawer" data-qe-home="${esc(home.id)}">`
			+ `<div class="pp-tl-qe-head"><span>Edit ${esc(person.isMe ? "your" : `${shared.first()}’s`)} dates at <b>${esc(home.label || "this place")}</b></span>`
			+ `<button type="button" class="linkbtn" data-edit-home="${esc(home.id)}">Manage all residents</button></div>`
			+ rowsHtml
			+ (quickEdit.error ? `<p class="pp-problem" role="alert">${esc(quickEdit.error)}</p>` : "")
			+ `<div class="pp-tl-qe-foot">`
			+ `<button type="button" class="linkbtn" data-qe-add>+ Add return stay</button>`
			+ `<span class="spacer"></span>`
			+ `<button type="button" class="btn" data-qe-cancel>Cancel</button>`
			+ `<button type="button" class="btn primary" data-qe-save>Save</button>`
			+ `</div></div>`;
	}

	function residentsSummary(otherIds) {
		if (!otherIds.length) return "";
		const shown = otherIds.slice(0, 3).map(nameOf);
		const extra = otherIds.length > 3 ? ` +${otherIds.length - 3}` : "";
		return `with ${shown.join(", ")}${extra}`;
	}

	function gapRowDesktopHtml(gap) {
		return `<div class="pp-tl-gap">`
			+ `<span class="pp-tl-gap-text">Gap: ${esc(gap.label)}</span>`
			+ `<button type="button" class="linkbtn" data-add-gap="${esc(gap.from)}|${esc(gap.to)}">+ Add place</button>`
			+ `</div>`;
	}

	function gapRowMobileHtml(gap) {
		return `<div class="pp-mob-item pp-mob-gap">`
			+ `<div class="pp-mob-rail"><span class="pp-mob-dot pp-mob-dot-gap"></span><span class="pp-mob-yr">${esc(gap.from.slice(0, 4))}</span></div>`
			+ `<div class="pp-mob-gap-card"><span>Gap: ${esc(gap.label)}</span><button type="button" class="linkbtn" data-add-gap="${esc(gap.from)}|${esc(gap.to)}">+ Add place</button></div>`
			+ `</div>`;
	}

	/** Places gap prompts immediately before the first row that starts at or after the gap's end. */
	function interleaveWithGaps(rows, gaps) {
		const out = [];
		const remaining = [...gaps];
		for (const row of rows) {
			const firstStart = row.bars[0]?.from ? periodStart(row.bars[0].from) : null;
			while (remaining.length && firstStart && remaining[0].beforeMonth <= firstStart) {
				out.push({ type: "gap", gap: remaining.shift() });
			}
			out.push({ type: "row", row });
		}
		for (const gap of remaining) out.push({ type: "gap", gap });
		return out;
	}

	function timelineDesktopHtml(person, model) {
		if (!model.rows.length) {
			return `<p class="pp-tl-empty">No places recorded yet.</p>`;
		}
		const { ticks, axis } = model;
		const gridlines = ticks.filter((t) => !t.isNow).map((tick) => `<span class="pp-tl-grid" style="left:${tick.left.toFixed(3)}%"></span>`).join("");
		const diedLine = axis.diedLinePct != null
			? `<span class="pp-tl-died-line" style="left:${axis.diedLinePct.toFixed(3)}%" aria-hidden="true"></span>`
			: "";
		const diedTag = axis.diedLinePct != null
			? `<span class="pp-tl-died-tag" style="left:${axis.diedLinePct.toFixed(3)}%">${esc(axis.diedLabel)}</span>`
			: "";
		const axisHtml = `<div class="pp-tl-axis">`
			+ `<div class="pp-tl-id-col">Place</div>`
			+ `<div class="pp-tl-track-col">`
			+ ticks.map((tick) => `<span class="pp-tl-tick${tick.isNow ? " is-now" : ""}" style="left:${tick.left.toFixed(3)}%">${esc(tick.label)}</span>`).join("")
			+ diedTag
			+ `</div>`
			+ `<div class="pp-tl-acts-col"></div>`
			+ `</div>`;

		const items = interleaveWithGaps(model.rows, model.gaps);
		const bodyHtml = items.map((entry) => {
			if (entry.type === "gap") return gapRowDesktopHtml(entry.gap);
			const { row } = entry;
			const { home, color, bars, otherResidentIds, placed, photoCount } = row;
			const stayIds = bars.map((b) => b.stayId).join(",");
			const spans = bars.map((b) => period(b.from, b.to)).join(", ");
			const extraParts = [];
			const withText = residentsSummary(otherResidentIds);
			if (withText) extraParts.push(withText);
			if (!placed) extraParts.push("not on map");
			const kindBadge = home.kind && home.kind !== "home" ? `<span class="pp-tl-kind">${esc(KIND_WORD[home.kind] ?? "Place")}</span>` : "";

			const barsHtml = bars.map((bar) => {
				const flags = [
					bar.isNarrow ? "is-narrow" : "",
					bar.overlaps ? "is-overlap" : "",
					bar.overflowsDeath ? "is-death-conflict" : "",
					bar.openEnd ? "is-open" : "",
				].filter(Boolean).join(" ");
				const title = `${home.label || "Place"} · ${period(bar.from, bar.to)}${bar.ageSpan ? ` (${bar.ageSpan})` : ""}`;
				const extLabel = bar.isNarrow && bar.duration
					? `<span class="pp-tl-ext pp-tl-ext-${bar.labelSide}" style="${bar.labelSide === "right" ? `left:calc(${bar.right.toFixed(3)}% + 0.375rem)` : `right:calc(${(100 - bar.left).toFixed(3)}% + 0.375rem)`}">${esc(bar.duration)}</span>`
					: "";
				const insideLabel = !bar.isNarrow && bar.duration ? `<span class="pp-tl-bar-lbl">${esc(bar.duration)}</span>` : "";
				const overflowTail = bar.overflowWidth > 0.2
					? `<span class="pp-tl-overflow" style="left:${bar.overflowLeft.toFixed(3)}%;width:${bar.overflowWidth.toFixed(3)}%" aria-hidden="true"></span>`
					: "";
				return `<div class="pp-tl-bar ${flags}" data-bar-home="${esc(home.id)}" data-bar-stay="${esc(bar.stayId)}" `
					+ `style="left:${bar.left.toFixed(3)}%;width:${bar.width.toFixed(3)}%;--stay-fill:${color.fill};--stay-border:${color.border}" `
					+ `title="${esc(title)}" tabindex="0" role="button" aria-label="${esc(title)}. Click to edit dates">`
					+ `<span class="pp-tl-handle pp-tl-handle-l" data-drag-edge="from" data-home-id="${esc(home.id)}" data-stay-id="${esc(bar.stayId)}" title="Drag to change start month"></span>`
					+ insideLabel
					+ `<span class="pp-tl-handle pp-tl-handle-r" data-drag-edge="to" data-home-id="${esc(home.id)}" data-stay-id="${esc(bar.stayId)}" title="Drag to change end month"></span>`
					+ `<span class="pp-tl-drag-tip" data-drag-tip hidden></span>`
					+ `</div>`
					+ overflowTail
					+ extLabel;
			}).join("");

			const photosBtn = placed
				? `<button type="button" class="linkbtn pp-tl-photos" data-home-photos="${esc(home.id)}">Photos${photoCount > 0 ? ` (${photoCount})` : ""}</button>`
				: "";
			const isExpanded = quickEdit?.homeId === home.id;

			return `<div class="pp-tl-row-wrap${isExpanded ? " is-editing" : ""}" data-row-home="${esc(home.id)}">`
				+ `<div class="pp-tl-row">`
				+ `<div class="pp-tl-id-col">`
				+ `<span class="pp-tl-swatch" style="background:${color.fill}" aria-hidden="true"></span>`
				+ `<div class="pp-tl-id-text">`
				+ `<span class="pp-tl-name">${esc(home.label || "Unnamed place")}${kindBadge}</span>`
				+ `<span class="pp-tl-sub">${esc(spans)}</span>`
				+ (extraParts.length ? `<span class="pp-tl-with">${esc(extraParts.join(" · "))}</span>` : "")
				+ `</div></div>`
				+ `<div class="pp-tl-track-col" data-tl-track>${gridlines}${diedLine}${barsHtml}</div>`
				+ `<div class="pp-tl-acts-col">${photosBtn}`
				+ `<button type="button" class="linkbtn" data-quick-edit="${esc(home.id)}" aria-expanded="${isExpanded}">Edit</button>`
				+ `<button type="button" class="pp-del" data-drop-stays="${esc(home.id)}|${esc(stayIds)}" aria-label="Remove ${esc(person.isMe ? "your" : `${shared.first()}’s`)} stay at ${esc(home.label || "this place")}" title="Remove stay">×</button>`
				+ `</div></div>`
				+ quickEditDrawerHtml(person, home)
				+ `</div>`;
		}).join("");

		return `<div class="pp-tl" role="region" aria-label="Places timeline">${axisHtml}${bodyHtml}</div>`;
	}

	function timelineMobileHtml(person, model) {
		if (!model.rows.length) return "";
		const items = interleaveWithGaps(model.rows, model.gaps);
		const cardsHtml = items.map((entry) => {
			if (entry.type === "gap") return gapRowMobileHtml(entry.gap);
			const { row } = entry;
			const { home, color, bars, otherResidentIds, placed, photoCount } = row;
			const stayIds = bars.map((b) => b.stayId).join(",");
			const startYear = bars[0]?.from ? bars[0].from.slice(0, 4) : "—";
			const kindBadge = home.kind && home.kind !== "home" ? `<span class="pp-tl-kind">${esc(KIND_WORD[home.kind] ?? "Place")}</span>` : "";
			const hasOverlap = bars.some((b) => b.overlaps);
			const hasDeathConflict = bars.some((b) => b.overflowsDeath);
			const staysListHtml = bars.map((bar) => `<div class="pp-mob-span"><span>${esc(period(bar.from, bar.to))}</span>${bar.ageSpan ? `<span class="pp-mob-age">${esc(bar.ageSpan)}</span>` : ""}</div>`).join("");
			const withText = residentsSummary(otherResidentIds);
			const warnings = [
				hasDeathConflict ? '<span class="pp-mob-warn is-death">Runs past death date</span>' : "",
				hasOverlap ? '<span class="pp-mob-warn is-overlap">Overlaps another home</span>' : "",
			].filter(Boolean).join("");
			const isExpanded = quickEdit?.homeId === home.id;

			return `<div class="pp-mob-item">`
				+ `<div class="pp-mob-rail"><span class="pp-mob-dot" style="background:${color.fill}"></span><span class="pp-mob-yr">${esc(startYear)}</span></div>`
				+ `<div class="pp-mob-card" style="--stay-fill:${color.fill};--stay-soft:${color.soft}">`
				+ `<div class="pp-mob-head"><b>${esc(home.label || "Unnamed place")}</b>${kindBadge}</div>`
				+ staysListHtml
				+ (withText ? `<div class="pp-mob-with">${esc(withText)}</div>` : "")
				+ (warnings ? `<div class="pp-mob-warns">${warnings}</div>` : "")
				+ `<div class="pp-mob-acts">`
				+ `<button type="button" class="btn" data-quick-edit="${esc(home.id)}" aria-expanded="${isExpanded}">Edit</button>`
				+ (placed ? `<button type="button" class="btn" data-home-photos="${esc(home.id)}">Photos${photoCount > 0 ? ` (${photoCount})` : ""}</button>` : "")
				+ `<button type="button" class="pp-del" data-drop-stays="${esc(home.id)}|${esc(stayIds)}" aria-label="Remove ${esc(person.isMe ? "your" : `${shared.first()}’s`)} stay at ${esc(home.label || "this place")}" title="Remove stay">×</button>`
				+ `</div>`
				+ quickEditDrawerHtml(person, home)
				+ `</div></div>`;
		}).join("");

		const diedMarker = model.axis?.diedLabel
			? `<div class="pp-mob-item pp-mob-died"><div class="pp-mob-rail"><span class="pp-mob-dot pp-mob-dot-died"></span><span class="pp-mob-yr">${esc(person.died.slice(0, 4))}</span></div><div class="pp-mob-died-label">${esc(model.axis.diedLabel)}</div></div>`
			: "";

		return `<div class="pp-tl-mob" role="region" aria-label="Places timeline (mobile)">${cardsHtml}${diedMarker}</div>`;
	}

	function workLifeline(stays, person) {
		const line = layoutLifeline(stays, { born: person.born, died: person.died });
		if (!line) return "";
		const diedRule = line.diedLeft != null ? `<span class="pp-life-died" style="left:${line.diedLeft.toFixed(3)}%" aria-hidden="true"></span>` : "";
		return `<div class="pp-life" style="height:${line.lanes * 1.1 + 1.2}rem" role="img" aria-label="Years at workplaces">${diedRule}${line.bars.map((bar) => `<i class="k-${esc(bar.kind)}" style="left:${bar.left}%;width:${bar.width}%;top:${bar.lane * 1.1}rem" title="${esc(bar.label)}"></i>`).join("")}<div class="pp-ticks">${line.ticks.map((tick) => `<span style="left:${tick.left}%">${tick.year}</span>`).join("")}</div></div>`;
	}

	function workRows(person) {
		const works = person.workplaces ?? [];
		const stays = works.flatMap((work) => work.stints.map((stint) => ({ work, stint })));
		const rows = stays.map(({ work, stint }) => {
			const sites = SITE_TEXT(work.sites ?? []);
			return `<div class="pp-addr"><span class="pp-ak k-work">${esc(WORK_TYPES.find(([type]) => type === work.type)?.[1] ?? "Work")}</span><span class="pp-at"><b>${esc(work.name)}</b><span>${esc(period(stint.from, stint.to))}${sites ? ` · ${esc(sites)}` : " · no office yet"}</span></span>`
				+ `<button type="button" class="linkbtn" data-edit-work="${esc(work.id)}">Edit</button><button type="button" class="pp-del" data-drop-stint="${esc(work.id)}|${esc(stint.id)}" aria-label="Remove" title="Remove">×</button></div>`;
		}).join("");
		return { stays, rows };
	}

	function render() {
		const person = shared.person;
		if (!person) return;
		if (quickEdit && !(person.homes ?? []).some((home) => home.id === quickEdit.homeId)) {
			quickEdit = null;
		}
		const first = person.isMe ? null : shared.first();
		currentModel = buildLifeTimeline(person);
		const work = workRows(person);
		el.innerHTML = `<section class="pp-es pp-tl-sec">`
			+ `<div class="pp-tl-hdr"><h3>${first ? `Where ${esc(first)} has lived` : "Where you have lived"}</h3>`
			+ `<button type="button" class="btn" data-act="addhome">+ Add a place</button></div>`
			+ deathTipHtml(currentModel.deathConflicts, person)
			+ overlapTipHtml(currentModel.overlaps)
			+ timelineDesktopHtml(person, currentModel)
			+ timelineMobileHtml(person, currentModel)
			+ suggestionsHtml(person)
			+ `</section>`
			+ `<section class="pp-es"><h3>${first ? `Where ${esc(first)} has worked` : "Where you have worked"}</h3>`
			+ workLifeline(work.stays.map(({ work: place, stint }) => ({ from: stint.from, to: stint.to, kind: "work", label: `${place.name} · ${stint.from || stint.to ? period(stint.from, stint.to) : "any time"}` })), person)
			+ work.rows + '<button type="button" class="linkbtn" data-act="addwork">+ Add a workplace</button></section>';
		loadSuggestions(person);
	}

	const SITE_TEXT = (sites) => ["office", "cabin", "other"].map((kind) => [kind, sites.filter((site) => (site.kind ?? "office") === kind).length]).filter(([, count]) => count)
		.map(([kind, count]) => `${count} ${kind === "office" ? (count === 1 ? "office" : "offices") : kind === "cabin" ? (count === 1 ? "cabin" : "cabins") : (count === 1 ? "other place" : "other places")}`).join(" · ");

	// ---------- People the family says probably lived there too ----------
	function suggestionsHtml(person) {
		const mine = suggestions.filter((entry) => entry.personId === person.id && entry.label !== undefined);
		if (!mine.length) return "";
		const reason = (entry) => sentence(entry.personId, entry.via.personId, entry.isChild ? "child" : "partner", who());
		return `<div class="pp-kin"><h4>Probably lived here too</h4>${mine.map((entry) => {
			const years = yearsSpan(entry.from, entry.to);
			const place = entry.label || "the home";
			const spanLabel = years ? `${place} (${years})` : place;
			return `<div class="pp-fsug"><span class="pp-fs-t">${esc(entry.label || "A home")}?</span><span class="pp-fs-why">${esc([reason(entry), years].filter(Boolean).join(" · "))}</span><span class="pp-fs-b"><button type="button" class="btn primary" data-home-yes="${esc(entry.key)}" aria-label="Yes: lived at ${esc(spanLabel)}">Yes</button><button type="button" class="btn" data-home-no="${esc(entry.key)}" aria-label="No: did not live at ${esc(spanLabel)}">No</button></span></div>`;
		}).join("")}</div>`;
	}

	async function loadSuggestions(person) {
		const homeStamp = `${person.id}:${(person.homes ?? []).map((h) => `${h.id}:${(h.stays ?? []).length}`).join(",")}`;
		if (suggestFor === homeStamp) return;
		suggestFor = homeStamp;
		try {
			const answer = await people.householdSuggestions();
			const mine = answer.suggestions.filter((entry) => entry.personId === person.id);
			const withLabels = await households.withHomes(mine);
			suggestions = withLabels;
			if (shared.person === person && !el.hidden) render();
		} catch (error) {
			if (error?.name !== "AbortError") suggestFor = null;
		}
	}

	// ---------- Quick-edit drawer handlers ----------
	function handleQuickEditInput(event) {
		if (!quickEdit) return;
		const target = event.target;
		if (target.dataset?.qeField) {
			const stay = quickEdit.stays.find((s) => s.uid === target.dataset.qeUid);
			if (!stay) return;
			const month = readMonth(target.value);
			stay[target.dataset.qeField] = month === null ? target.value : month;
			if (event.type === "change" && month && month.length !== 4 && target.value !== dayShown(month)) {
				target.value = dayShown(month);
			}
			if (target.dataset.qeField === "to" && month && stay.still) {
				stay.still = false;
				const box = target.closest(".pp-tl-qe-row")?.querySelector("[data-qe-still]");
				if (box) box.checked = false;
			}
			quickEdit.error = "";
		} else if (target.dataset?.qeStill) {
			const stay = quickEdit.stays.find((s) => s.uid === target.dataset.qeStill);
			if (!stay) return;
			stay.still = target.checked;
			if (stay.still) {
				stay.to = "";
				const toInput = target.closest(".pp-tl-qe-row")?.querySelector('[data-qe-field="to"]');
				if (toInput) toInput.value = "";
			}
			quickEdit.error = "";
		}
	}

	function saveQuickEdit(person) {
		if (!quickEdit) return;
		const updated = [];
		const added = [];
		for (const stay of quickEdit.stays) {
			const from = parseMonth(stay.from);
			const to = stay.still ? "" : parseMonth(stay.to);
			if (from === null || to === null) {
				quickEdit.error = "Choose a month or a year, or leave it empty.";
				render();
				return;
			}
			const problem = validateLifespanPeriod(person, from || null, to || null, { still: stay.still, requireEndWhenDied: true });
			if (problem) {
				quickEdit.error = problem;
				render();
				return;
			}
			const normFrom = from || null;
			const normTo = stay.still ? null : (to || null);
			if (stay.stayId) updated.push({ stayId: stay.stayId, from: normFrom, to: normTo });
			else added.push({ personId: person.id, from: normFrom, to: normTo });
		}
		const payload = {
			...(updated.length ? { stays: updated } : {}),
			...(added.length ? { addStays: added } : {}),
			...(quickEdit.removedStayIds.length ? { removeStays: quickEdit.removedStayIds } : {}),
		};
		const homeId = quickEdit.homeId;
		quickEdit = null;
		shared.write(() => people.updateHome(homeId, payload), "Stay dates updated");
	}

	// ---------- Pointer drag on timeline stay bars ----------
	el.addEventListener("pointerdown", (event) => {
		const handle = event.target.closest("[data-drag-edge]");
		const person = shared.person;
		if (!handle || !person || !currentModel?.axis) return;
		const barEl = handle.closest(".pp-tl-bar");
		const trackEl = handle.closest("[data-tl-track]");
		if (!barEl || !trackEl) return;
		const homeId = handle.dataset.homeId;
		const stayId = handle.dataset.stayId;
		const edge = handle.dataset.dragEdge;
		const row = currentModel.rows.find((r) => r.home.id === homeId);
		const bar = row?.bars.find((b) => b.stayId === stayId);
		if (!bar) return;

		event.preventDefault();
		event.stopPropagation();
		barEl.classList.add("is-dragging");
		handle.setPointerCapture?.(event.pointerId);
		const { axis } = currentModel;
		const origFromIdx = monthIndex(bar.from, false) ?? axis.minIdx;
		const origToIdx = monthIndex(bar.to, true) ?? (axis.diedMaxIdx ?? axis.maxIdx - 1);
		drag = {
			pointerId: event.pointerId,
			handle,
			barEl,
			trackRect: trackEl.getBoundingClientRect(),
			homeId,
			stayId,
			edge,
			axis,
			origFromIdx,
			origToIdx,
			currentIdx: edge === "from" ? origFromIdx : origToIdx,
			moved: false,
		};
	});

	el.addEventListener("pointermove", (event) => {
		if (!drag || event.pointerId !== drag.pointerId) return;
		const { trackRect, axis, edge, origFromIdx, origToIdx, barEl } = drag;
		const rel = Math.max(0, Math.min(1, (event.clientX - trackRect.left) / Math.max(1, trackRect.width)));
		let targetIdx = axis.minIdx + Math.round(rel * axis.spanMonths);
		const minAllowed = Math.max(1800 * 12, axis.bornMinIdx ?? 1800 * 12);
		const maxAllowed = axis.diedMaxIdx != null ? axis.diedMaxIdx : axis.maxIdx - 1;
		if (edge === "from") {
			targetIdx = Math.max(minAllowed, Math.min(origToIdx, targetIdx));
		} else {
			targetIdx = Math.max(origFromIdx, Math.min(maxAllowed, targetIdx));
		}
		if (targetIdx !== drag.currentIdx) drag.moved = true;
		drag.currentIdx = targetIdx;

		const leftIdx = edge === "from" ? targetIdx : origFromIdx;
		const rightIdx = edge === "to" ? targetIdx : origToIdx;
		const leftPct = Math.max(0, Math.min(100, ((leftIdx - axis.minIdx) / axis.spanMonths) * 100));
		const rightPct = Math.max(0, Math.min(100, ((rightIdx + 1 - axis.minIdx) / axis.spanMonths) * 100));
		barEl.style.left = `${leftPct.toFixed(3)}%`;
		barEl.style.width = `${Math.max(1.2, rightPct - leftPct).toFixed(3)}%`;
		const tip = barEl.querySelector("[data-drag-tip]");
		if (tip) {
			tip.hidden = false;
			tip.textContent = monthWord(monthFromIndex(targetIdx));
		}
	});

	function endDrag(commitChange) {
		if (!drag) return;
		const active = drag;
		drag = null;
		active.barEl.classList.remove("is-dragging");
		const tip = active.barEl.querySelector("[data-drag-tip]");
		if (tip) tip.hidden = true;
		if (commitChange && active.moved) {
			const nextMonth = monthFromIndex(active.currentIdx);
			const stayPatch = { stayId: active.stayId, [active.edge]: nextMonth };
			shared.write(() => people.updateHome(active.homeId, { stays: [stayPatch] }), `Updated stay to ${monthWord(nextMonth)}`);
		} else {
			render();
		}
	}

	el.addEventListener("pointerup", (event) => {
		if (drag && event.pointerId === drag.pointerId) endDrag(true);
	});
	el.addEventListener("pointercancel", (event) => {
		if (drag && event.pointerId === drag.pointerId) endDrag(false);
	});

	el.addEventListener("input", handleQuickEditInput);
	el.addEventListener("change", handleQuickEditInput);

	el.addEventListener("keydown", (event) => {
		const bar = event.target.closest(".pp-tl-bar");
		if (bar && (event.key === "Enter" || event.key === " ")) {
			event.preventDefault();
			if (shared.person) openQuickEdit(shared.person, bar.dataset.barHome);
		}
	});

	el.addEventListener("click", (event) => {
		const person = shared.person;
		if (!person) return;
		const bar = event.target.closest(".pp-tl-bar");
		if (bar && !event.target.closest("[data-drag-edge]")) {
			openQuickEdit(person, bar.dataset.barHome);
			return;
		}
		const button = event.target.closest("button");
		if (!button) return;
		const commit = (save, message, options = { quiet: false }) => shared.write(save, message, options);
		const notice = (save, message, options = {}) => shared.write(save, message, options);

		if (button.dataset.act === "addhome") {
			openHomeSheet({ env, person, commit });
		} else if (button.dataset.addGap) {
			const [from, to] = button.dataset.addGap.split("|");
			openHomeSheet({ env, person, commit, initialPeriod: { from, to } });
		} else if (button.dataset.quickEdit) {
			openQuickEdit(person, button.dataset.quickEdit);
		} else if (button.dataset.editHome) {
			quickEdit = null;
			openHomeSheet({ env, person, home: (person.homes ?? []).find((home) => home.id === button.dataset.editHome), commit });
		} else if (button.dataset.homePhotos) {
			context.showFilters({ home: { selected: [`home:home:${button.dataset.homePhotos}`], excluded: [] } });
		} else if (button.dataset.dropStays) {
			const [homeId, idsCsv] = button.dataset.dropStays.split("|");
			const removeStays = idsCsv.split(",").filter(Boolean);
			if (quickEdit?.homeId === homeId) quickEdit = null;
			notice(() => people.updateHome(homeId, { removeStays }), "Stay removed");
		} else if (button.dataset.shortenDeath !== undefined) {
			const conflicts = currentModel?.deathConflicts;
			if (!conflicts) return;
			const group = people.newGroup();
			const byHome = new Map();
			for (const entry of conflicts.fixableHomes) {
				if (!byHome.has(entry.homeId)) byHome.set(entry.homeId, []);
				byHome.get(entry.homeId).push({ stayId: entry.stayId, to: conflicts.diedEnd });
			}
			const byWork = new Map();
			for (const entry of conflicts.fixableWorks) {
				if (!byWork.has(entry.workplaceId)) byWork.set(entry.workplaceId, []);
				byWork.get(entry.workplaceId).push({ stintId: entry.stintId, to: conflicts.diedEnd });
			}
			notice(async () => {
				let last = null;
				for (const [homeId, stays] of byHome) last = await people.updateHome(homeId, { stays }, "person_page", group);
				for (const [workId, stints] of byWork) last = await people.updateWorkplace(workId, { stints }, "person_page", group);
				return last ?? { group };
			}, `Shortened dates to ${conflicts.diedLabel}`, { group });
		} else if (button.dataset.resolveOverlap !== undefined) {
			const overlap = currentModel?.overlaps?.[Number(button.dataset.resolveOverlap)];
			if (!overlap?.suggestedEnd) return;
			notice(
				() => people.updateHome(overlap.earlier.homeId, { stays: [{ stayId: overlap.earlier.stayId, to: overlap.suggestedEnd }] }),
				`Ended ${overlap.earlier.label} in ${overlap.suggestedEndLabel}`,
			);
		} else if (button.dataset.qeUntil) {
			if (!quickEdit) return;
			const stay = quickEdit.stays.find((s) => s.uid === button.dataset.qeUntil);
			if (!stay) return;
			stay.to = button.dataset.untilMonth;
			stay.still = false;
			render();
		} else if (button.dataset.qeAdd !== undefined) {
			if (!quickEdit) return;
			const diedEnd = diedMonthEnd(person.died);
			quickEdit.stays.push({ uid: `qe_${++nextStayUid}`, stayId: null, from: "", to: diedEnd ?? "", still: !diedEnd });
			render();
		} else if (button.dataset.qeDrop) {
			if (!quickEdit || quickEdit.stays.length <= 1) return;
			const idx = quickEdit.stays.findIndex((s) => s.uid === button.dataset.qeDrop);
			if (idx >= 0) {
				const [dropped] = quickEdit.stays.splice(idx, 1);
				if (dropped.stayId) quickEdit.removedStayIds.push(dropped.stayId);
				render();
			}
		} else if (button.dataset.qeCancel !== undefined) {
			quickEdit = null;
			render();
		} else if (button.dataset.qeSave !== undefined) {
			saveQuickEdit(person);
		} else if (button.dataset.act === "addwork") {
			openWorkSheet({ env, person, commit });
		} else if (button.dataset.editWork) {
			openWorkSheet({ env, person, workplace: person.workplaces.find((work) => work.id === button.dataset.editWork), commit });
		} else if (button.dataset.dropStint) {
			const [workplaceId, stintId] = button.dataset.dropStint.split("|");
			notice(() => people.updateWorkplace(workplaceId, { removeStints: [stintId] }), "Taken off that workplace");
		} else if (button.dataset.homeYes) {
			const entry = suggestions.find((item) => item.key === button.dataset.homeYes);
			if (!entry) return;
			suggestions = suggestions.filter((item) => item !== entry);
			households.forget();
			notice(
				() => people.updateHome(entry.homeId, { addStays: [stayFromSuggestion(entry)] }),
				`${person.name} lived at ${entry.label || "the home"} too`,
			);
		} else if (button.dataset.homeNo) {
			const entry = suggestions.find((item) => item.key === button.dataset.homeNo);
			if (!entry) return;
			suggestions = suggestions.filter((item) => item !== entry);
			notice(() => people.rejectHomeMember(entry.homeId, person.id, "person_page"), "Won’t be suggested again");
		}
	});

	return { el, render };
}
