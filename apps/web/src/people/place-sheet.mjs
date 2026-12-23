// "What is this place?": a place the photos keep coming back to is someone's home, a workplace, a place people go
// (a bar, a café, a shop) or just an area. Only a home belongs to someone. The map says what is there, so a place
// people go can be named from it. Saving tells the photos taken there what they are.
import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { placesNear } from "../map/pin-map.mjs";
import {
	diedMonthEnd,
	findMatchingHome,
	prefillResidentStay,
	validateLifespanPeriod,
} from "./life-timeline.mjs";
import { HOME_KINDS, householdCandidates, parseMonth, SITE_KINDS, WORK_TYPES } from "./model.mjs";
import { applyUntilDied, periodHtml, takePeriodEvent } from "./period-fields.mjs";
import { mountPlacePicker } from "./place-picker.mjs";
import { mountPicker } from "./picker.mjs";
import { AREA_SIZES, cleanHomeAddress, initialPlaceLabel, placeWhen, radiusFor, saidLabel, shortStreet } from "./places-model.mjs";

const MODES = [["home", "Someone’s home"], ["work", "A workplace"], ["venue", "A place people go"], ["area", "An area"]];
const VENUES = [["bar", "Bar or pub"], ["restaurant", "Restaurant"], ["cafe", "Café"], ["shop", "Shop"], ["sport", "Gym or sport"], ["culture", "Culture"], ["hotel", "Hotel"], ["airport", "Airport"], ["other", "Other"]];
/** Map places that are someone's work more often than somewhere people go: offered first as a workplace. */
const WORKLIKE = /office|company|industrial|aerodrome|airport|hospital|clinic|school|college|university|kindergarten|government|townhall|police|fire_station|courthouse|bank|factory|works|warehouse|studio|research/;
/** How far a known workplace's sites may be from this place to be offered for it, in metres. */
const KNOWN_NEAR = 5_000;
/** The kind of a map feature, in the words of the kinds people can choose from. */
const venueOf = (kind = "") => (/bar|pub|nightclub|biergarten/.test(kind) ? "bar" : /restaurant|fast_food|food_court/.test(kind) ? "restaurant" : /cafe|bakery|ice_cream|coffee/.test(kind) ? "cafe"
	: /hotel|hostel|guest_house|motel/.test(kind) ? "hotel" : /aerodrome|airport/.test(kind) ? "airport" : /fitness|sport|gym|swimming|stadium|pitch|climbing/.test(kind) ? "sport"
		: /theatre|cinema|museum|gallery|arts|music|concert|library|attraction/.test(kind) ? "culture" : /market|shop|store|mall|clothes|shoes|department|convenience|books|electronics|florist|jewelry|hardware/.test(kind) ? "shop" : "other");

/**
 * @param {object} options
 * @param {import("./people-page.mjs").Env} options.env
 * @param {object} options.place  a place people keep coming back to, as the engine gives it
 * @param {string[]} [options.pictures]  addresses of photos taken there, never sensitive ones
 * @param {() => void} options.saved  something was saved; read the places again
 */
export function openPlaceSheet({ env, place, pictures: pics = [], saved }) {
	const { people, index, pictures: faces } = env;
	const state = {
		mode: place.hint === "work" ? "work" : place.hint === "home" || place.hint === "cabin" ? "home" : "venue",
		homeKind: place.hint === "cabin" ? "cabin" : "home",
		siteKind: place.hint === "cabin" ? "cabin" : "office",
		venueKind: "other",
		workType: "employer",
		workName: "",
		owner: null,
		// A place said from one photo holds for every year until a period is given.
		from: place.fromPhoto ? "" : place.firstDay.slice(0, 7),
		to: place.fromPhoto ? "" : place.lastDay.slice(0, 7),
		still: place.fromPhoto || new Date().getFullYear() - Number(place.lastDay.slice(0, 4)) <= 1,
		members: new Map(),
		workers: new Set(),
		areaSize: AREA_SIZES[1][0],
		pois: [],
		/** The workplaces the library knows; null until read. The one chosen, when the place is one of its sites. */
		workplaces: null,
		workplaceId: null,
		/** Existing library homes for duplicate-address reuse detection in home mode. */
		knownHomes: [],
		homesCheckFailed: false,
		matchedHome: null,
		forceSeparateHome: false,
		/** The airport the place is at, as the engine names it: { name } or null. Also added as a place people go when on. */
		airport: null,
		alsoAirport: true,
	};
	if (state.still) state.to = "";

	let residentPicker = null;
	const modal = openModal({ title: "What is this place?", sub: place.fromPhoto ? "Where this photo was taken" : placeWhen(place), className: "pp-dialog pp-whose", onClose: () => { picker?.destroy(); residentPicker?.destroy(); } });
	modal.body.innerHTML = `${pics.length ? `<div class="pp-strip small">${pics.map((src) => `<img src="${esc(src)}" alt="" loading="lazy">`).join("")}</div>` : ""}`
		+ `<div class="pp-modes" role="group" aria-label="What it is">${MODES.map(([mode, label]) => `<button type="button" data-mode="${mode}" class="${state.mode === mode ? "on" : ""}" aria-pressed="${state.mode === mode}">${label}</button>`).join("")}</div>`
		+ '<div data-place></div><div class="pp-form-plain" data-body></div><p class="pp-note" data-note></p><p class="pp-problem" role="alert" data-problem hidden></p>';
	modal.foot.innerHTML = `<button type="button" class="btn" data-modal-close>Cancel</button>${place.fromPhoto ? "" : '<button type="button" class="linkbtn" data-act="dismiss">Not important</button>'}<span class="spacer"></span>`
		+ '<button type="button" class="btn primary" data-act="save">Save</button>';
	const $ = (selector) => modal.el.querySelector(selector);

	let lastSuggested = initialPlaceLabel(place, state.mode);
	let userEditedLabel = false;
	const picker = mountPlacePicker($("[data-place]"), {
		engine: env.context.engine,
		pin: [place.latitude, place.longitude],
		radius: radiusFor(state, place.radiusM),
		label: lastSuggested,
		labelText: "Name",
		onChange: () => {
			updateHomeMatch();
			drawNote();
			loadPois();
		},
	});
	modal.el.querySelector("[data-label]")?.addEventListener("input", () => { userEditedLabel = true; });
	modal.el.querySelector("[data-place] .pp-aq")?.addEventListener("input", () => updateHomeMatch());
	setTimeout(() => picker.resize(), 50);
	// What the map knows is here, once its data has loaded: the places to go, and names a workplace may have.
	let poiRun = 0;
	function loadPois() {
		const { map, position } = { map: picker.state.map, position: picker.state.position };
		if ((state.mode !== "venue" && state.mode !== "work") || !map || !position) return;
		const run = ++poiRun;
		map.map.once("idle", () => {
			if (run !== poiRun) return;
			state.pois = placesNear(map, position, state.mode === "work" ? 250 : 120);
			if (state.mode === "venue" || state.mode === "work") drawBody();
		});
		loadAirport(position);
	}
	setTimeout(loadPois, 600);

	/** Whether the person chose what the place is: an airport then never changes it for them. */
	let modeChosen = false;
	function setMode(mode) {
		state.mode = mode;
		modal.el.querySelectorAll("[data-mode]").forEach((other) => {
			other.classList.toggle("on", other.dataset.mode === mode);
			other.setAttribute("aria-pressed", String(other.dataset.mode === mode));
		});
		if (!userEditedLabel && (picker.state.autoLabel || picker.state.label.trim() === lastSuggested)) {
			const foundLine = picker.state.found?.list?.[0]?.line ?? "";
			const nextLabel = initialPlaceLabel(place, mode)
				|| (mode === "home" || mode === "work" ? foundLine : shortStreet(foundLine, place.town));
			lastSuggested = nextLabel;
			picker.setLabel(nextLabel, { auto: !nextLabel });
		}
		applyRadius();
		drawBody();
		loadPois();
	}

	// An airport is somewhere people go as much as anyone's workplace: the engine says when the place is at one.
	let airportRun = 0;
	function loadAirport([lat, lon]) {
		const run = ++airportRun;
		env.context.engine.geodata.name(lat, lon).then(({ place: named }) => {
			if (run !== airportRun) return;
			const before = state.airport?.name ?? null;
			state.airport = named?.placeHow === "airport" && named.feature ? { name: named.feature.name } : null;
			if ((state.airport?.name ?? null) === before) return;
			if (state.airport) {
				// To most people an airport is a place they go, whoever works there: it opens as one, named.
				if (state.venueKind === "other") state.venueKind = "airport";
				if (!modeChosen && state.mode === "work") setMode("venue");
				if (!picker.state.label.trim()) {
					picker.state.label = state.airport.name;
					picker.state.autoLabel = false;
					const field = modal.el.querySelector("[data-label]");
					if (field) field.value = state.airport.name;
				}
			}
			drawBody();
		}, () => {});
	}

	// The workplaces and homes the library knows, for duplicate-place reuse.
	people.workplaces().then(({ workplaces }) => {
		state.workplaces = workplaces ?? [];
		if (state.mode === "work") drawBody();
	}, () => { state.workplaces = []; });
	if (typeof people.homes === "function") {
		people.homes().then(({ homes }) => {
			state.knownHomes = homes ?? [];
			state.homesCheckFailed = false;
			updateHomeMatch();
		}, (error) => {
			state.knownHomes = [];
			state.homesCheckFailed = true;
			console.warn("Could not load saved places for duplicate check:", error);
			if (state.mode === "home") drawBody();
		});
	}

	function updateHomeMatch() {
		const query = modal.el.querySelector("[data-place] .pp-aq")?.value ?? "";
		const match = findMatchingHome(state.knownHomes, { label: picker.state.label, position: picker.state.position })
			?? (query.trim() ? findMatchingHome(state.knownHomes, { label: query }) : null);
		if (match?.id !== state.matchedHome?.id) state.forceSeparateHome = false;
		state.matchedHome = match;
		if (state.mode === "home") drawBody();
	}

	const metres = ([lat1, lon1], [lat2, lon2]) => {
		const rad = Math.PI / 180;
		const x = (lon2 - lon1) * rad * Math.cos(((lat1 + lat2) / 2) * rad);
		return Math.hypot(x, (lat2 - lat1) * rad) * 6_371_000;
	};
	const distanceText = (m) => (m < 1_000 ? `${Math.round(m / 10) * 10} m` : `${(m / 1_000).toFixed(1)} km`);

	/**
	 * What the Workplace field offers: workplaces the library knows with a site near this place, then those of the people
	 * who worked here (you first), then named places on the map, workplace-like ones first.
	 */
	function workSuggestions() {
		const position = picker.state.position ?? [place.latitude, place.longitude];
		const workers = new Set([...state.workers, ...index.all().filter((person) => person.isMe).map((person) => person.id)]);
		// One workplace per name: the record with the most people stands for the others of that name.
		const byName = new Map();
		for (const workplace of state.workplaces ?? []) {
			const key = workplace.name.trim().toLowerCase();
			const kept = byName.get(key);
			if (!kept) byName.set(key, { ...workplace, sites: [...workplace.sites], people: [...workplace.people] });
			else {
				if (workplace.people.length > kept.people.length) kept.id = workplace.id;
				kept.sites.push(...workplace.sites);
				kept.people.push(...workplace.people);
			}
		}
		const known = [...byName.values()].map((workplace) => {
			const near = Math.min(Infinity, ...workplace.sites.map((site) => metres(position, [site.latitude, site.longitude])));
			const theirs = workplace.people.filter((entry) => workers.has(entry.personId)).map((entry) => index.get(entry.personId)).filter(Boolean);
			const who = theirs.length ? (theirs[0].isMe ? "where you worked" : `where ${theirs[0].shortName || theirs[0].name} worked`) : "";
			return { workplace, near, who };
		}).filter((entry) => entry.near <= KNOWN_NEAR || entry.who)
			.sort((a, b) => a.near - b.near)
			.slice(0, 6)
			.map(({ workplace, near, who }) => ({ key: `known:${workplace.id}`, name: workplace.name, sub: near <= KNOWN_NEAR ? distanceText(near) : who, workplace }));
		const names = new Set(known.map((entry) => entry.name.toLowerCase()));
		const fromMap = [];
		for (const poi of [...(state.airport ? [{ name: state.airport.name, kind: "airport", metres: 0 }] : []), ...state.pois]) {
			const key = poi.name.toLowerCase();
			if (names.has(key)) continue;
			names.add(key);
			fromMap.push(poi);
		}
		fromMap.sort((a, b) => Number(!WORKLIKE.test(a.kind)) - Number(!WORKLIKE.test(b.kind)) || a.metres - b.metres);
		return [...known, ...fromMap.slice(0, 4).map((poi) => ({ key: `map:${poi.name}`, name: poi.name, sub: poi.kind.replace(/_/g, " ") }))];
	}

	const members = () => {
		if (state.members.size || !state.owner) return;
		const owner = index.get(state.owner);
		if (!owner) return;
		// Partners and children of the person are offered, ticked; the person themself is not a member of their own place.
		people.personCore(state.owner).then((person) => {
			for (const entry of householdCandidates(person.links ?? []).filter((candidate) => index.get(candidate.personId))) state.members.set(entry.personId, { on: entry.on, child: entry.child });
			if (state.mode === "home") drawBody();
		}).catch(() => {});
	};

	const ownerPerson = () => (state.owner ? index.get(state.owner) : null);
	const period = () => `${periodHtml(state, { died: state.mode === "home" ? ownerPerson()?.died : null })}`;
	const seg = (key, items, current, label) => `<div class="seg tiny" role="group" aria-label="${label}">${items.map(([value, text]) => `<button type="button" data-${key}="${value}" class="${current === value ? "on" : ""}" aria-pressed="${current === value}">${text}</button>`).join("")}</div>`;
	const chip = (id, on, attr) => `<button type="button" ${attr}="${esc(id)}" class="pp-wc ${on ? "on" : ""}" aria-pressed="${on}">${faces.avatar(index.get(id), 1.4)}${esc(index.get(id)?.isMe ? "You" : index.get(id)?.shortName || index.get(id)?.name || "Someone")}</button>`;

	function drawBody() {
		residentPicker?.destroy();
		residentPicker = null;
		const body = $("[data-body]");
		if (state.mode === "home") {
			const owner = ownerPerson();
			const hints = [...index.all().filter((person) => person.isMe), ...(place.people ?? []).map((entry) => index.get(entry.personId)).filter(Boolean)].map((person) => ({ personId: person.id, note: person.isMe ? "you" : "in these photos" }));
			const match = state.matchedHome;
			const matchResidents = match ? new Set((match.stays ?? []).map((s) => s.personId)).size : 0;
			const reuseHtml = match
				? `<div class="pp-reuse"><div class="pp-reuse-bar${state.forceSeparateHome ? " is-separate" : ""}"><span>${state.forceSeparateHome
					? `Saving as a separate place.`
					: `<strong>Already saved: ${esc(match.label || "Saved place")} (${matchResidents} ${matchResidents === 1 ? "resident" : "residents"})</strong> — will add stay to this place.`}</span>`
					+ `<button type="button" class="linkbtn" data-act="reuse-toggle">${state.forceSeparateHome ? "Add to saved place" : "Save separately"}</button></div></div>`
				: state.homesCheckFailed
					? `<div class="pp-reuse"><div class="pp-reuse-bar is-separate" role="status"><span>Could not check saved places right now. Saving will create a new place record.</span></div></div>`
					: "";
			body.innerHTML = seg("homekind", HOME_KINDS, state.homeKind, "What kind of place")
				+ reuseHtml
				+ `<div class="pp-frow"><span class="pp-fl">Whose</span>${owner ? `<span class="chip"><span class="lbl">${esc(owner.name)}</span><button type="button" class="x" data-act="noowner" aria-label="Choose someone else">×</button></span>` : '<div data-owner></div>'}</div>`
				+ period()
				+ (state.members.size ? `<div class="pp-frow pp-with"><span class="pp-fl">Lived here too</span><div class="pp-chips" role="group" aria-label="Who lived here too">${[...state.members].map(([id, entry]) => chip(id, entry.on, "data-member")).join("")}</div></div>` : "")
				+ (owner ? '<div class="pp-frow pp-pick-res"><span class="pp-fl">Add someone</span><div class="pp-pick-host" data-home-add-person></div></div>' : "");
			const host = body.querySelector("[data-owner]");
			if (host) {
				mountPicker(host, {
					index,
					pictures: faces,
					allowNew: false,
					hints: () => hints,
					label: "Whose place",
					placeholder: "Type a name",
					onChoose: ({ personId }) => {
						state.owner = personId;
						const chosen = index.get(personId);
						const diedEnd = diedMonthEnd(chosen?.died);
						if (diedEnd) {
							state.still = false;
							if (!state.to || state.to > diedEnd) state.to = diedEnd;
						}
						state.members.clear();
						members();
						drawBody();
						drawNote();
					},
				});
			}
			const addHost = body.querySelector("[data-home-add-person]");
			if (addHost) {
				residentPicker = mountPicker(addHost, {
					index,
					pictures: faces,
					allowNew: false,
					label: "Add another resident",
					placeholder: "+ Add someone…",
					exclude: () => new Set([state.owner, ...state.members.keys()].filter(Boolean)),
					hints: () => [],
					onChoose: ({ personId }) => {
						if (!personId || personId === state.owner) return;
						state.members.set(personId, { on: true, child: false });
						drawBody();
					},
				});
			}
		} else if (state.mode === "work") {
			const guesses = [...index.all().filter((person) => person.isMe), ...(place.people ?? []).map((entry) => index.get(entry.personId)).filter(Boolean)];
			const workers = [...new Map(guesses.map((person) => [person.id, person])).values()].slice(0, 12);
			const offers = workSuggestions();
			body.innerHTML = `<div class="pp-frow"><label class="pp-fl" for="pp-wname">Workplace</label><input id="pp-wname" data-field="workname" type="text" value="${esc(state.workName)}" placeholder="Company, client or school" autocomplete="off" maxlength="200"></div>`
				+ (offers.length ? `<div class="pp-frow pp-pois"><span class="pp-fl">Known</span><div class="pp-chips">${offers.map((offer) => `<button type="button" data-offer="${esc(offer.key)}" class="${offer.workplace && offer.workplace.id === state.workplaceId ? "on" : ""}"><b>${esc(offer.name)}</b>${offer.sub ? `<small>${esc(offer.sub)}</small>` : ""}</button>`).join("")}</div></div>` : "")
				+ (state.workplaceId ? '<p class="pp-note">This place becomes another site of that workplace.</p>' : "")
				+ seg("worktype", WORK_TYPES, state.workType, "What kind of workplace") + seg("sitekind", SITE_KINDS, state.siteKind, "What kind of place")
				+ (state.airport ? `<label class="pp-check"><input type="checkbox" data-field="alsoairport"${state.alsoAirport ? " checked" : ""}> Also a place people go: ${esc(state.airport.name)}</label>` : "")
				+ (workers.length ? `<div class="pp-frow pp-with"><span class="pp-fl">Who worked here</span><div class="pp-chips" role="group" aria-label="Who worked here">${workers.map((person) => chip(person.id, state.workers.has(person.id), "data-worker")).join("")}</div></div>` : "") + period();
		} else {
			const here = [...(state.airport ? [{ name: state.airport.name, kind: "airport", metres: 0 }] : []), ...state.pois.filter((poi) => poi.name !== state.airport?.name)];
			state.here = here;
			body.innerHTML = (state.mode === "venue" && here.length ? `<div class="pp-frow pp-pois"><span class="pp-fl">Here</span><div class="pp-chips">${here.slice(0, 8).map((poi, at) => `<button type="button" data-poi="${at}"><b>${esc(poi.name)}</b><small>${esc(poi.kind.replace(/_/g, " "))}${poi.metres > 15 ? ` · ${poi.metres} m` : ""}</small></button>`).join("")}</div></div>` : "")
				+ (state.mode === "venue" ? `<div class="pp-frow"><span class="pp-fl">Kind</span>${seg("venuekind", VENUES, state.venueKind, "What kind of place")}</div>` : "")
				+ (state.mode === "area" ? `<div class="pp-frow"><span class="pp-fl">Size</span>${seg("areasize", AREA_SIZES.map(([metres, text]) => [String(metres), text]), String(state.areaSize), "How big the area is")}</div>` : "");
		}
		check();
	}

	function drawNote() {
		const { radius } = picker.state;
		const name = picker.state.label.trim();
		const owner = state.owner ? index.get(state.owner) : null;
		const said = owner ? saidLabel(state.homeKind, owner) : "";
		const says = {
			home: owner ? `Photos taken within ${radius} m of the pin between these dates will be labeled “${said}”.` : `Photos taken within ${radius} m of the pin between these dates will say whose place it was.`,
			work: `Photos taken here while ${state.workers.size ? "those people" : "anyone"} worked there will say they were taken at work${state.workName.trim() ? `, at ${state.workName.trim()}` : ""}.`,
			venue: `Photos within ${Math.min(radius, 90)} m will be at ${name ? `“${name}”` : "this place"} in Places, and belong to nobody’s home or workplace.`,
			area: `Photos in this area will be at ${name ? `“${name}”` : "this place"} in Places, and belong to nobody’s home or workplace.`,
		};
		$("[data-note]").textContent = says[state.mode];
	}

	/** The radius the mode, the kind and the size ask for; the circle on the map follows. */
	function applyRadius() {
		picker.setRadius(radiusFor(state, place.radiusM));
	}

	function problem() {
		if (state.mode === "home" || state.mode === "work") {
			const from = parseMonth(state.from);
			const to = state.still ? "" : parseMonth(state.to);
			if (from === null || to === null) return "Choose a month or a year, or leave it empty.";
			if (state.mode === "home") {
				const targetPerson = ownerPerson();
				return validateLifespanPeriod(targetPerson, from || null, to || null, { still: state.still, requireEndWhenDied: Boolean(targetPerson?.died) });
			}
			for (const workerId of state.workers) {
				const worker = index.get(workerId);
				const err = validateLifespanPeriod(worker, from || null, to || null, { still: state.still, requireEndWhenDied: Boolean(worker?.died) });
				if (err) return `${worker?.shortName || worker?.name || "Worker"}: ${err}`;
			}
			return validateLifespanPeriod(null, from || null, to || null, { still: state.still, requireEndWhenDied: false });
		}
		return "";
	}

	function check() {
		drawNote();
		const text = problem();
		$("[data-problem]").hidden = !text;
		$("[data-problem]").textContent = text;
		$("[data-act=save]").disabled = Boolean(text);
	}

	const changed = (event) => {
		const target = event.target;
		if (target.dataset.field === "workname") {
			state.workName = target.value;
			// A name typed over a known workplace's name makes a workplace of its own.
			const chosen = state.workplaces?.find((workplace) => workplace.id === state.workplaceId);
			if (chosen && chosen.name !== target.value.trim()) state.workplaceId = null;
		} else if (target.dataset.field === "alsoairport") state.alsoAirport = target.checked;
		else if (takePeriodEvent(event, state, modal.el) === "typing") return;
		check();
	};
	modal.el.addEventListener("input", changed);
	modal.el.addEventListener("change", changed);
	modal.el.addEventListener("click", (event) => {
		const button = event.target.closest("button");
		if (!button) return;
		const d = button.dataset;
		const mark = (key, value) => {
			state[key] = value;
			modal.el.querySelectorAll(`[data-${key.toLowerCase()}]`).forEach((other) => {
				other.classList.toggle("on", other === button);
				other.setAttribute("aria-pressed", String(other === button));
			});
			check();
		};
		if (applyUntilDied(button, state, modal.el)) {
			check();
		} else if (d.mode) {
			modeChosen = true;
			setMode(d.mode);
		} else if (d.act === "reuse-toggle") {
			state.forceSeparateHome = !state.forceSeparateHome;
			drawBody();
		} else if (d.homekind) {
			mark("homeKind", d.homekind);
			applyRadius();
		} else if (d.areasize) {
			mark("areaSize", Number(d.areasize));
			applyRadius();
		}
		else if (d.worktype) mark("workType", d.worktype);
		else if (d.sitekind) mark("siteKind", d.sitekind);
		else if (d.venuekind) mark("venueKind", d.venuekind);
		else if (d.act === "noowner") {
			state.owner = null;
			state.members.clear();
			drawBody();
		} else if (d.member) {
			state.members.get(d.member).on = !state.members.get(d.member).on;
			drawBody();
		} else if (d.worker) {
			state.workers.has(d.worker) ? state.workers.delete(d.worker) : state.workers.add(d.worker);
			drawBody();
		} else if (d.offer !== undefined) {
			const offer = workSuggestions().find((entry) => entry.key === d.offer);
			if (!offer) return;
			state.workName = offer.name;
			state.workplaceId = offer.workplace?.id ?? null;
			if (offer.workplace?.type) state.workType = offer.workplace.type;
			drawBody();
		} else if (d.poi !== undefined) {
			const poi = (state.here ?? state.pois)[Number(d.poi)];
			if (!poi) return;
			userEditedLabel = true;
			picker.setLabel(poi.name, { auto: false });
			state.venueKind = venueOf(poi.kind);
			drawBody();
		} else if (d.near !== undefined) {
			userEditedLabel = true;
		} else if (d.act === "dismiss") dismiss();
		else if (d.act === "save" && !button.disabled) save();
	});

	function tell(work, message) {
		modal.close();
		work().then((answer) => {
			env.say(message, () => people.undo(answer.changeSetId, "what_is_this_place").then(() => saved()));
			saved();
		}).catch((error) => env.say(error.message));
	}

	function dismiss() {
		tell(() => people.dismissPlace({ lat: place.latitude, lon: place.longitude }, Math.min(250, Math.max(60, place.radiusM))), "Place dismissed");
	}

	function save() {
		if (problem()) return;
		const { position, radius, label } = picker.state;
		const name = label.trim();
		// Something missing is said in a notice, and the dialog stays.
		if (state.mode === "home" && !state.owner) return env.say("Choose whose place it is first");
		if (state.mode === "work" && !state.workName.trim()) return env.say("Give the workplace a name first");
		if ((state.mode === "venue" || state.mode === "area") && !name) return env.say("Give the place a name first");
		const [lat, lon] = position ?? [place.latitude, place.longitude];
		const location = { lat, lon };
		const from = state.from || null;
		const to = state.still ? null : state.to || null;
		if (state.mode === "home") {
			const chosen = [...state.members]
				.filter(([, entry]) => entry.on)
				.map(([personId, entry]) => {
					const who = index.get(personId);
					const pre = prefillResidentStay(who, from, to, { isChildLink: entry.child });
					return { personId, from: pre.from || null, to: pre.still ? null : (pre.to || null) };
				});
			const reusing = state.matchedHome && !state.forceSeparateHome;
			const payload = reusing
				? { homeId: state.matchedHome.id, from, to, ...(chosen.length ? { stays: chosen } : {}), makeRoom: false }
				: { kind: state.homeKind, ...(name ? { label: name } : {}), location, radius, from, to, ...(chosen.length ? { stays: chosen } : {}) };
			tell(() => people.addHome(state.owner, payload, "what_is_this_place"), `Photos there now say “${saidLabel(state.homeKind, index.get(state.owner) ?? { name: "Someone" })}”`);
		} else if (state.mode === "work") {
			const workers = [...state.workers].map((personId) => ({ personId, from, to }));
			const office = { location, radius: Math.max(120, radius), label: name, kind: state.siteKind };
			const workName = state.workName.trim();
			const withPeople = workers.length ? `, with ${workers.length} ${workers.length === 1 ? "person" : "people"}` : "";
			// The airport is also a place people go, kept as a place of its own.
			const airport = state.airport && state.alsoAirport ? () => people.addVenue({ name: state.airport.name, kind: "airport", location, radius: 90 }, "what_is_this_place") : null;
			const work = state.workplaceId
				? () => people.updateWorkplace(state.workplaceId, { offices: [office], people: workers }, "what_is_this_place")
				: () => people.addWorkplace({ name: workName, type: state.workType, offices: [office], people: workers }, "what_is_this_place");
			tell(async () => {
				const answer = await work();
				if (airport) await airport().catch(() => null);
				return answer;
			}, state.workplaceId ? `${workName} now has this place too${withPeople}` : `${workName} added${withPeople}`);
		} else {
			const pinMoved = position && (Math.abs(position[0] - place.latitude) > 1e-6 || Math.abs(position[1] - place.longitude) > 1e-6);
			const venueAddress = state.mode === "venue"
				? (picker.state.found?.list?.[0]?.line || (!pinMoved ? cleanHomeAddress(place.address, place.country) : "") || "")
				: "";
			tell(() => people.addVenue({
				name,
				kind: state.mode === "area" ? "area" : state.venueKind,
				location,
				radius: state.mode === "area" ? radius : Math.min(radius, 90),
				...(venueAddress ? { address: venueAddress } : {}),
			}, "what_is_this_place"), `${name} added to Places`);
		}
	}

	drawBody();
	members();
}
