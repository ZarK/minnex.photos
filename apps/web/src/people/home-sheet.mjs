// A physical place (home, cabin, school, etc.) with independent per-person stays:
// - Duplicate-address detection and reuse via GET /api/app/homes
// - Independent per-resident stays with multiple return stays per person
// - Quick family chips PLUS an always-available searchable "+ Add someone…" picker
// - Automatic lifespan clamping and minor-age prefill (zero "As a child" controls)
// - Deceased people never default to "Still there"
import { dayShown, installDayPicker } from "../ui/day-picker.mjs";
import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { betweenPeriod, betweenText, monthWord, roomFor, roomNotice } from "./home-room.mjs";
import {
	diedMonthEnd,
	findMatchingHome,
	prefillResidentStay,
	validateLifespanPeriod,
} from "./life-timeline.mjs";
import { HOME_KINDS, HOME_RADIUS, householdCandidates, parseMonth, placeNeeds } from "./model.mjs";
import { monthInputHtml, readMonth } from "./period-fields.mjs";
import { mountPicker } from "./picker.mjs";
import { mountPlacePicker } from "./place-picker.mjs";

let nextRowUid = 0;

/**
 * @param {object} options
 * @param {import("./people-page.mjs").Env} options.env
 * @param {object} options.person  the person whose page opened the sheet (with links, born, died)
 * @param {object | null} [options.home]  an existing home to edit (solo or shared)
 * @param {(save: () => Promise<unknown>, message: string, options?: { quiet?: boolean }) => void} options.commit
 * @param {{ before?: object, after?: object } | null} [options.between]
 * @param {{ from?: string, to?: string } | null} [options.initialPeriod]
 * @param {string} [options.kind]
 * @param {string | string[]} [options.search]
 */
export function openHomeSheet({ env, person, home = null, commit, between = null, initialPeriod = null, kind = "home", search = "" }) {
	const { people, index, pictures } = env;
	const personDiedEnd = diedMonthEnd(person.died);
	const seedPeriod = between
		? betweenPeriod(between.before, between.after)
		: initialPeriod
			? { from: initialPeriod.from ?? "", to: initialPeriod.to ?? "" }
			: { from: "", to: "" };

	const initialStays = [];
	if (home) {
		const rawStays = [...(home.stays ?? [])].sort((a, b) => {
			if (a.personId === person.id && b.personId !== person.id) return -1;
			if (b.personId === person.id && a.personId !== person.id) return 1;
			return (a.from ?? "0").localeCompare(b.from ?? "0") || a.id.localeCompare(b.id);
		});
		for (const stay of rawStays) {
			const who = stay.personId === person.id ? person : index.get(stay.personId);
			initialStays.push({
				uid: `hs_${++nextRowUid}`,
				stayId: stay.id,
				personId: stay.personId,
				from: stay.from ?? "",
				to: stay.to ?? "",
				still: !stay.to && !who?.died,
				origFrom: stay.from ?? null,
				origTo: stay.to ?? null,
			});
		}
	} else {
		const initialTo = seedPeriod.to || (personDiedEnd ?? "");
		initialStays.push({
			uid: `hs_${++nextRowUid}`,
			stayId: null,
			personId: person.id,
			from: seedPeriod.from,
			to: initialTo,
			still: !initialTo && !personDiedEnd,
			origFrom: null,
			origTo: null,
		});
	}

	const familyLinks = householdCandidates(person.links ?? []).filter((entry) => index.get(entry.personId));
	const childLinkIds = new Set(familyLinks.filter((entry) => entry.child).map((entry) => entry.personId));

	const state = {
		kind: home?.kind ?? kind,
		stays: initialStays,
		removedStayIds: [],
		knownHomes: [],
		homesCheckFailed: false,
		matchedHome: null,
		forceSeparate: false,
	};

	const modal = openModal({
		title: home ? "Manage place & residents" : between ? "A place in between" : "Add a place",
		sub: person.name,
		className: "pp-dialog pp-home-dialog",
		onClose: () => {
			picker?.destroy();
			personPicker?.destroy();
		},
	});
	modal.body.innerHTML = `<div class="pp-form-plain">`
		+ `${between ? `<p class="pp-lsent">${esc(betweenText(between.before, between.after))}</p>` : ""}`
		+ `<div class="seg" role="group" aria-label="What kind of place">${HOME_KINDS.map(([k, label]) => `<button type="button" data-kind="${k}" class="${state.kind === k ? "on" : ""}" aria-pressed="${state.kind === k}">${label}</button>`).join("")}</div>`
		+ `<div data-place></div>`
		+ `<div class="pp-reuse" data-reuse hidden></div>`
		+ `<div class="pp-fit" data-fit hidden></div>`
		+ `<div class="pp-residents" data-residents></div>`
		+ `<div class="pp-add-res" data-add-res></div>`
		+ `<p class="pp-problem" role="alert" data-problem hidden></p>`
		+ `</div>`;
	modal.foot.innerHTML = `<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn primary" data-save disabled>${home ? "Save" : "Add"}</button>`;
	const $ = (selector) => modal.el.querySelector(selector);

	let personPicker = null;
	const picker = mountPlacePicker($("[data-place]"), {
		engine: env.context.engine,
		pin: home?.latitude != null ? [home.latitude, home.longitude] : null,
		radius: home?.radiusM ?? HOME_RADIUS[state.kind],
		label: home?.label ?? "",
		labelText: "Name",
		search,
		onChange: () => {
			updateDuplicateMatch();
			check();
		},
	});
	const searchInput = $("[data-place] .pp-aq");
	if (searchInput && !home) {
		searchInput.addEventListener("input", () => {
			updateDuplicateMatch();
			check();
		});
	}
	setTimeout(() => picker.resize(), 50);

	// Load existing library homes for duplicate-address detection when adding a new place.
	if (!home && typeof people.homes === "function") {
		people.homes().then((answer) => {
			state.knownHomes = answer?.homes ?? [];
			state.homesCheckFailed = false;
			updateDuplicateMatch();
			check();
		}, (error) => {
			state.knownHomes = [];
			state.homesCheckFailed = true;
			console.warn("Could not load saved places for duplicate check:", error);
			drawReuseBanner();
		});
	}

	function whoFor(personId) {
		return personId === person.id ? person : index.get(personId) ?? { id: personId, name: "Someone" };
	}

	function primarySpan() {
		const mine = state.stays.find((s) => s.personId === person.id) ?? state.stays[0];
		return {
			from: mine?.from || null,
			to: mine?.still ? null : (mine?.to || null),
		};
	}

	function updateDuplicateMatch() {
		if (home) return;
		const { label, position } = picker.state;
		const query = $("[data-place] .pp-aq")?.value ?? "";
		const match = findMatchingHome(state.knownHomes, { label, position })
			?? (query.trim() ? findMatchingHome(state.knownHomes, { label: query }) : null);
		if (match?.id !== state.matchedHome?.id) {
			state.forceSeparate = false;
		}
		state.matchedHome = match;
		drawReuseBanner();
	}

	function drawReuseBanner() {
		const host = $("[data-reuse]");
		if (!host) return;
		const match = !home && state.matchedHome ? state.matchedHome : null;
		if (!match) {
			if (!home && state.homesCheckFailed) {
				host.hidden = false;
				host.innerHTML = `<div class="pp-reuse-bar is-separate" role="status"><span>Could not check saved places right now. Saving will create a new place record.</span></div>`;
				return;
			}
			host.hidden = true;
			host.innerHTML = "";
			return;
		}
		const residentCount = new Set((match.stays ?? []).map((s) => s.personId)).size;
		const countText = `${residentCount} ${residentCount === 1 ? "resident" : "residents"}`;
		host.hidden = false;
		const stayOwner = person.isMe ? "your" : `${person.shortName || person.name}’s`;
		if (state.forceSeparate) {
			host.innerHTML = `<div class="pp-reuse-bar is-separate"><span>Saving as a separate place.</span>`
				+ `<button type="button" class="linkbtn" data-reuse-toggle>Add stay to “${esc(match.label || "Saved place")}” instead</button></div>`;
		} else {
			host.innerHTML = `<div class="pp-reuse-bar"><span><strong>Already saved: ${esc(match.label || "Saved place")} (${esc(countText)})</strong> — this will add ${esc(stayOwner)} stay to the existing place instead of creating a duplicate.</span>`
				+ `<button type="button" class="linkbtn" data-reuse-toggle>Save as separate place</button></div>`;
		}
	}

	function drawResidents() {
		installDayPicker();
		const host = $("[data-residents]");
		if (!host) return;
		const groups = [];
		const byPerson = new Map();
		for (const stay of state.stays) {
			if (!byPerson.has(stay.personId)) {
				const group = { personId: stay.personId, stays: [] };
				byPerson.set(stay.personId, group);
				groups.push(group);
			}
			byPerson.get(stay.personId).stays.push(stay);
		}

		host.innerHTML = `<div class="pp-res-head"><span class="pp-fl">Residents &amp; stay dates</span></div>`
			+ groups.map((group) => {
				const who = whoFor(group.personId);
				const diedEnd = diedMonthEnd(who?.died);
				const labelName = who?.isMe ? "You" : (who?.name || "Someone");
				const stayRows = group.stays.map((stay) => {
					const trailing = diedEnd
						? `<button type="button" class="linkbtn pp-until-died" data-stay-until="${esc(stay.uid)}" data-until-month="${esc(diedEnd)}">Until ${esc(monthWord(diedEnd))}</button>`
						: `<label class="pp-chk"><input type="checkbox" data-stay-still="${esc(stay.uid)}" ${stay.still ? "checked" : ""}>Still there</label>`;
					const canRemove = state.stays.length > 1;
					return `<div class="pp-res-stay" data-stay-uid="${esc(stay.uid)}">`
						+ `<span class="pp-res-lbl">From</span>`
						+ monthInputHtml(stay.from, `From month for ${labelName}`, `data-stay-field="from" data-stay-uid="${esc(stay.uid)}"`)
						+ `<span class="pp-res-lbl">to</span>`
						+ monthInputHtml(stay.to, `To month for ${labelName}`, `data-stay-field="to" data-stay-uid="${esc(stay.uid)}"`)
						+ trailing
						+ (canRemove ? `<button type="button" class="pp-del" data-drop-stay="${esc(stay.uid)}" aria-label="Remove stay for ${esc(labelName)}" title="Remove stay">×</button>` : "")
						+ `</div>`;
				}).join("");
				return `<div class="pp-res-group" data-res-person="${esc(group.personId)}">`
					+ `<div class="pp-res-who">${pictures.avatar(who, 1.6)}<span class="pp-res-name">${esc(labelName)}</span>`
					+ (diedEnd ? `<span class="pp-res-died">Died ${esc(monthWord(diedEnd))}</span>` : "")
					+ `<button type="button" class="linkbtn pp-res-more" data-add-stay="${esc(group.personId)}">+ Add another stay</button>`
					+ `</div>${stayRows}</div>`;
			}).join("");
		drawAddResident();
	}

	function drawAddResident() {
		const host = $("[data-add-res]");
		if (!host) return;
		personPicker?.destroy();
		personPicker = null;
		const existingIds = new Set(state.stays.map((s) => s.personId));
		const quickFamily = familyLinks.filter((entry) => !existingIds.has(entry.personId));
		const chipsHtml = quickFamily.length
			? `<div class="pp-frow pp-with"><span class="pp-fl">${state.kind === "home" ? "Family" : "Quick add"}</span><div class="pp-chips" role="group" aria-label="Quick-add family members">${quickFamily.map((entry) => {
				const who = index.get(entry.personId);
				return who ? `<button type="button" data-quick-add="${esc(entry.personId)}" class="pp-wc">${pictures.avatar(who, 1.4)}+ ${esc(who.isMe ? "You" : who.shortName || who.name)}</button>` : "";
			}).join("")}</div></div>`
			: "";
		host.innerHTML = chipsHtml
			+ `<div class="pp-frow pp-pick-res"><span class="pp-fl">Add resident</span><div class="pp-pick-host" data-person-picker></div></div>`;
		const pickerHost = host.querySelector("[data-person-picker]");
		if (pickerHost) {
			personPicker = mountPicker(pickerHost, {
				index,
				pictures,
				allowNew: false,
				label: "Add someone to this place",
				placeholder: "+ Add someone…",
				exclude: () => new Set(state.stays.map((s) => s.personId)),
				hints: () => [],
				onChoose: ({ personId }) => {
					if (!personId) return;
					addResidentStay(personId);
				},
			});
		}
	}

	function addResidentStay(personId) {
		const who = whoFor(personId);
		const { from: homeFrom, to: homeTo } = primarySpan();
		const prefilled = prefillResidentStay(who, homeFrom, homeTo, { isChildLink: childLinkIds.has(personId) });
		state.stays.push({
			uid: `hs_${++nextRowUid}`,
			stayId: null,
			personId,
			from: prefilled.from,
			to: prefilled.to,
			still: prefilled.still,
			origFrom: null,
			origTo: null,
		});
		drawResidents();
		check();
	}

	function problem() {
		if (state.stays.length === 0) return "Add at least one resident stay.";
		for (const stay of state.stays) {
			const who = whoFor(stay.personId);
			const from = parseMonth(stay.from);
			const to = stay.still ? "" : parseMonth(stay.to);
			if (from === null || to === null) return "Choose a month or a year, or leave it empty.";
			// Pre-existing unchanged stays (e.g. a deceased relative's older open-ended stay) must not block
			// editing another resident or adding someone new to this shared place.
			const unchanged = Boolean(stay.stayId)
				&& (from || null) === stay.origFrom
				&& (stay.still ? null : (to || null)) === stay.origTo;
			if (unchanged) continue;
			const err = validateLifespanPeriod(who, from || null, to || null, { still: stay.still, requireEndWhenDied: true });
			if (err) return `${who?.isMe ? "Your stay" : (who?.shortName || who?.name || "Resident")}: ${err}`;
		}
		return "";
	}

	function moves() {
		if (home || state.kind !== "home" || (state.matchedHome && !state.forceSeparate)) return [];
		const mine = state.stays.find((s) => s.personId === person.id);
		if (!mine) return [];
		const others = (person.homes ?? [])
			.filter((entry) => entry.kind === "home" && entry.id !== home?.id)
			.flatMap((entry) => (entry.stays ?? [])
				.filter((s) => s.personId === person.id)
				.map((s) => ({ id: entry.id, label: entry.label, from: s.from, to: s.to })));
		return roomFor(others, { from: parseMonth(mine.from) || null, to: mine.still ? null : parseMonth(mine.to) || null });
	}

	function check() {
		const text = problem();
		const fit = $("[data-fit]");
		const moved = text ? [] : moves();
		fit.hidden = !between || moved.length === 0;
		fit.innerHTML = moved.length ? `<span class="pp-fl">To fit</span><ul>${moved.map((move) => `<li>${esc(move.text)}</li>`).join("")}</ul>` : "";
		const reusing = !home && state.matchedHome && !state.forceSeparate;
		const { position, label } = picker.state;
		const said = text || (reusing ? "" : placeNeeds({ position, label }));
		const note = $("[data-problem]");
		note.hidden = !said;
		note.textContent = said;
		$("[data-save]").disabled = Boolean(text) || (!reusing && !position);
		$("[data-save]").textContent = home ? "Save" : reusing ? "Add stay" : "Add";
	}

	modal.el.addEventListener("click", (event) => {
		const button = event.target.closest("button");
		if (!button) return;
		if (button.dataset.kind) {
			state.kind = button.dataset.kind;
			modal.el.querySelectorAll("[data-kind]").forEach((other) => {
				other.classList.toggle("on", other === button);
				other.setAttribute("aria-pressed", String(other === button));
			});
			drawAddResident();
			check();
		} else if (button.dataset.reuseToggle !== undefined) {
			state.forceSeparate = !state.forceSeparate;
			drawReuseBanner();
			check();
		} else if (button.dataset.quickAdd) {
			addResidentStay(button.dataset.quickAdd);
		} else if (button.dataset.addStay) {
			const pid = button.dataset.addStay;
			const who = whoFor(pid);
			const diedEnd = diedMonthEnd(who?.died);
			state.stays.push({
				uid: `hs_${++nextRowUid}`,
				stayId: null,
				personId: pid,
				from: "",
				to: diedEnd ?? "",
				still: !diedEnd,
				origFrom: null,
				origTo: null,
			});
			drawResidents();
			check();
		} else if (button.dataset.dropStay) {
			if (state.stays.length <= 1) return;
			const idx = state.stays.findIndex((s) => s.uid === button.dataset.dropStay);
			if (idx >= 0) {
				const [removed] = state.stays.splice(idx, 1);
				if (removed.stayId) state.removedStayIds.push(removed.stayId);
				drawResidents();
				check();
			}
		} else if (button.dataset.stayUntil) {
			const stay = state.stays.find((s) => s.uid === button.dataset.stayUntil);
			if (!stay) return;
			stay.to = button.dataset.untilMonth;
			stay.still = false;
			const toInput = button.closest(".pp-res-stay")?.querySelector('[data-stay-field="to"]');
			if (toInput) toInput.value = dayShown(stay.to);
			check();
		} else if (button.dataset.save !== undefined && !button.disabled) {
			save();
		}
	});

	const handleStayChange = (event) => {
		const target = event.target;
		if (target.dataset?.stayField) {
			const stay = state.stays.find((s) => s.uid === target.dataset.stayUid);
			if (!stay) return;
			const month = readMonth(target.value);
			stay[target.dataset.stayField] = month === null ? target.value : month;
			if (month === null && event.type === "input") return;
			if (month && month.length !== 4 && event.type === "change" && target.value !== dayShown(month)) {
				target.value = dayShown(month);
			}
			if (target.dataset.stayField === "to" && month && stay.still) {
				stay.still = false;
				const box = target.closest(".pp-res-stay")?.querySelector("[data-stay-still]");
				if (box) box.checked = false;
			}
			check();
		} else if (target.dataset?.stayStill) {
			const stay = state.stays.find((s) => s.uid === target.dataset.stayStill);
			if (!stay) return;
			stay.still = target.checked;
			if (stay.still) {
				stay.to = "";
				const toInput = target.closest(".pp-res-stay")?.querySelector('[data-stay-field="to"]');
				if (toInput) toInput.value = "";
			}
			check();
		}
	};

	modal.el.addEventListener("input", handleStayChange);
	modal.el.addEventListener("change", handleStayChange);

	drawResidents();
	check();

	function save() {
		if (problem()) return;
		const { position, radius, label } = picker.state;
		const reusing = !home && state.matchedHome && !state.forceSeparate;
		if (!reusing && !position) return;

		if (home) {
			const updated = [];
			const added = [];
			for (const stay of state.stays) {
				const from = stay.from || null;
				const to = stay.still ? null : (stay.to || null);
				if (stay.stayId) {
					if (from !== stay.origFrom || to !== stay.origTo) {
						updated.push({ stayId: stay.stayId, from, to });
					}
				} else {
					added.push({ personId: stay.personId, from, to });
				}
			}
			const payload = {
				kind: state.kind,
				label: label.trim(),
				...(position ? { location: { lat: position[0], lon: position[1] } } : {}),
				radius,
				...(updated.length ? { stays: updated } : {}),
				...(added.length ? { addStays: added } : {}),
				...(state.removedStayIds.length ? { removeStays: state.removedStayIds } : {}),
			};
			modal.close();
			commit(() => people.updateHome(home.id, payload), "Place updated");
			return;
		}

		if (reusing) {
			const staysPayload = state.stays.map((stay) => ({
				personId: stay.personId,
				from: stay.from || null,
				to: stay.still ? null : (stay.to || null),
			}));
			const targetHome = state.matchedHome;
			modal.close();
			commit(
				() => people.addHome(null, { homeId: targetHome.id, stays: staysPayload, makeRoom: false }),
				`Added stay at ${targetHome.label || "saved place"}`,
			);
			return;
		}

		const mine = state.stays.find((s) => s.personId === person.id) ?? state.stays[0];
		const others = state.stays.filter((s) => s !== mine).map((stay) => ({
			personId: stay.personId,
			from: stay.from || null,
			to: stay.still ? null : (stay.to || null),
		}));
		const moved = moves();
		const payload = {
			kind: state.kind,
			label: label.trim(),
			location: { lat: position[0], lon: position[1] },
			radius,
			from: mine.from || null,
			to: mine.still ? null : (mine.to || null),
			...(others.length ? { stays: others } : {}),
		};
		modal.close();
		commit(() => people.addHome(mine.personId, payload), roomNotice(moved, "Place added"));
	}
}
