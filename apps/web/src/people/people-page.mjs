// The People section (FR-22-002, FR-22-004, FR-22-005): who is in the photos. The page draws at once from cheap
// answers and fills its sections in as they arrive; each section reads only what it shows, in pages. The sections
// that ask about people and places show a row or two of the most relevant cards, with more on request. A person
// has a page of their own at /people/<id>, its tab in ?tab=photos|about|faces. "Who you're with" is a tab of the
// section at /people/with, where people are sorted into circles. Each part follows the engine's
// changes on its own, only while it is in sight, with one coalesced read at a time. Pets are people of kind "animal":
// their faces are asked about in an animals' "Who is this?" of their own under "Is this…?", and a pet's page at
// /people/pets/<id> is the person page.
import { withBasePath } from "../engine/base-path.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { modalOpen } from "../ui/modal.mjs";
import { createLive } from "../shell/live.mjs";
import { createPeople } from "../engine/people.mjs";
import { createEveryone } from "./everyone.mjs";
import { createCircles } from "./circles.mjs";
import { createFamily } from "./family.mjs";
import { createIsThis } from "./is-this.mjs";
import { createPictures } from "./faces.mjs";
import { createIndex } from "./index.mjs";
import { pagePath } from "./model.mjs";
import { LONG_LIST_PACE, PEOPLE_EVENTS, PETS_EVENTS, PLACES_EVENTS, familyMatter, peopleMatter, petsMatter, placesMatter, samePersonMatter } from "./page-events.mjs";
import { createPersonPage } from "./person-page.mjs";
import { createPlaces } from "./places.mjs";
import { createSamePerson } from "./same-person.mjs";
import { createSetAsideLine } from "./set-aside.mjs";
import { createBirthdaysLine } from "./birthdays.mjs";
import { createWhoIsThis } from "./who-is-this.mjs";
import { openNewPerson } from "./new-person.mjs";
import { openNewPet } from "./new-pet.mjs";
import { openReviewFacesModal } from "./review-faces-modal.mjs";
import { createPets } from "./pets.mjs";
import { createWithPage } from "./with-page.mjs";

/** The tabs of the People section: everyone, and who you are with. */
const TABS = [["/people", "Everyone", "people"], ["/people/with", "Social circles", "with"]];
const tabsHtml = (on) => `<nav class="pp-tabs" aria-label="People">${TABS.map(([path, label, key]) => `<a href="${esc(withBasePath(path))}" data-go="${path}" class="${on === key ? "on" : ""}"${on === key ? ' aria-current="page"' : ""}>${label}</a>`).join("")}</nav>`;

/**
 * What every part of the section shares.
 * @typedef {object} Env
 * @property {ReturnType<typeof createPeople>} people
 * @property {ReturnType<typeof import("../engine/pets.mjs").createPets>} pets
 * @property {ReturnType<typeof createIndex>} index
 * @property {ReturnType<typeof createPictures>} pictures
 * @property {object} context  see shell/areas.mjs
 * @property {(message: string, undo?: () => Promise<unknown>, options?: { seconds?: number }) => void} say
 * @property {(path: string) => void} go
 * @property {() => void} refresh  read what the page shows again, quietly
 */

/** A read that waits while a sheet is open over the page, so nothing moves under it. */
const whenNoSheet = (read) => () => new Promise((resolve) => {
	const run = () => (modalOpen() ? setTimeout(run, 500) : resolve(read()));
	run();
});

/**
 * @param {HTMLElement} host
 * @param {object} context  see shell/areas.mjs
 */
export function mount(host, context) {
	const { events } = context.engine;
	const people = createPeople(context.engine.client);
	const pictures = createPictures(people, context.engine.items);
	const index = createIndex(people);
	/** @type {Env} */
	const env = { people, pets: context.engine.pets, index, pictures, context, say: (message, undo, options) => context.status(message, undo, options), go: (path) => context.go(path), refresh };

	host.innerHTML = '<div class="pp-page"></div>';
	const page = host.querySelector(".pp-page");
	let view = null;
	let shown = null;
	let inSight = false;
	// Everyone's names follow changes to people while the section is shown, at the pace a long list allows; the parts
	// read them.
	const names = createLive(events, PEOPLE_EVENTS, () => index.load(), { matters: peopleMatter, shown: false, ...LONG_LIST_PACE });
	/** The live parts of what is shown, each with the element whose being in sight it follows. */
	let parts = [];
	const seen = typeof IntersectionObserver === "function"
		? new IntersectionObserver((entries) => {
			for (const entry of entries) {
				const part = parts.find((candidate) => candidate.el === entry.target);
				if (!part || !inSight) continue;
				if (entry.isIntersecting) part.live.show();
				else part.live.hide();
			}
		}, { rootMargin: "300px 0px" })
		: null;

	/** A part that reads again when the engine changes what it shows, only while it is in sight; `pace` as createLive takes it. */
	function follow(el, read, eventNames = PEOPLE_EVENTS, matters = peopleMatter, pace = {}) {
		const live = createLive(events, eventNames, whenNoSheet(read), { matters, shown: inSight && !seen, ...pace });
		parts.push({ el, live });
		if (inSight) seen?.observe(el);
		return live;
	}

	function stopParts() {
		seen?.disconnect();
		for (const part of parts) part.live.stop();
		parts = [];
	}

	/** Reads again what the page shows: after a sheet that changed something closed. */
	function refresh() {
		names.poke();
		for (const part of parts) part.live.poke();
	}

	function leave() {
		stopParts();
		view?.destroy?.();
		view = null;
	}

	function addPerson() { openNewPerson(env); }

	function addPet() { openNewPet(env); }

	function reviewFaces() {
		openReviewFacesModal({
			env,
			onClosed: (changed) => {
				if (changed) refresh();
			},
		});
	}

	const hasShellHeader = typeof context.setHeader === "function";
	let lastNaming = null;
	let activeEveryone = null;
	let peopleSearchMode = null;

	function reviewLabels(naming) {
		const readyFaces = naming?.facesToConfirm ?? 0;
		const readyGroups = naming?.recurringGroups ?? 0;
		const show = readyFaces > 0 || readyGroups > 0;
		return {
			show,
			long: readyFaces > 0
				? `Review faces · ${fmt(readyFaces)} ready`
				: `Review faces · ${fmt(readyGroups)} to name`,
			short: readyFaces > 0
				? `Review · ${fmt(readyFaces)}`
				: `Review · ${fmt(readyGroups)}`,
		};
	}

	function peopleActionsHtml(naming) {
		const review = reviewLabels(naming);
		return `${review.show ? `<button type="button" class="btn primary" data-act="reviewfaces"><span class="pp-lbl-long">${esc(review.long)}</span><span class="pp-lbl-short">${esc(review.short)}</span></button>` : ""}`
			+ '<button type="button" class="btn" data-act="addperson"><span class="pp-lbl-long">Add a person</span><span class="pp-lbl-short">+ Person</span></button>'
			+ '<button type="button" class="btn" data-act="addpet"><span class="pp-lbl-long">Add a pet</span><span class="pp-lbl-short">+ Pet</span></button>';
	}

	function onPeopleHeaderAction(event) {
		if (event.target.closest('[data-act="reviewfaces"]')) reviewFaces();
		else if (event.target.closest('[data-act="addperson"]')) addPerson();
		else if (event.target.closest('[data-act="addpet"]')) addPet();
	}

	function syncPeopleHeader(naming = lastNaming) {
		if (!hasShellHeader) return;
		context.setHeader({
			title: "People",
			actionsHtml: peopleActionsHtml(naming),
			onAction: onPeopleHeaderAction,
		});
	}

	function clearPeopleSearch() {
		page.classList.remove("pp-searching");
		activeEveryone?.setQuery?.("");
	}

	function showPeople() {
		// Names are read first: the sections that mention people wait for them.
		index.load();
		const whoIsThis = createWhoIsThis(env);
		const animals = createWhoIsThis(env, { kind: "animal" });
		const setAside = createSetAsideLine(env);
		const head = (naming) => {
			if (!naming) return;
			lastNaming = naming;
			const said = [`${fmt(naming.people)} ${naming.people === 1 ? "person" : "people"}`];
			if (naming.recurringGroups) said.push(`${fmt(naming.recurringGroups)} to name`);
			if (naming.namedForYou) said.push(`${fmt(naming.namedForYou)} auto-named`);
			if (naming.facesToConfirm) said.push(`${fmt(naming.facesToConfirm)} faces to confirm`);
			const meta = page.querySelector("[data-meta]");
			if (meta) meta.innerHTML = esc(said.join(" · "));
			const reviewBtn = page.querySelector('[data-act="reviewfaces"]');
			if (reviewBtn) {
				const review = reviewLabels(naming);
				reviewBtn.hidden = !review.show;
				if (review.show) {
					reviewBtn.innerHTML = `<span class="pp-lbl-long">${esc(review.long)}</span><span class="pp-lbl-short">${esc(review.short)}</span>`;
				}
			}
			syncPeopleHeader(naming);
			whoIsThis.setNaming(naming);
			animals.setNaming(naming);
			setAside.setNaming(naming);
		};
		const everyone = createEveryone(env, { onNaming: head });
		activeEveryone = everyone;
		const samePerson = createSamePerson(env);
		const isThis = createIsThis(env);
		const family = createFamily(env);
		const pets = createPets(env);
		const circles = createCircles(env);
		const places = createPlaces(env);
		const birthdays = createBirthdaysLine(env);
		const inlineHead = hasShellHeader
			? ""
			: '<div class="ctx-row"><h1>People</h1><button type="button" class="btn primary" data-act="reviewfaces" hidden><span class="pp-lbl-long">Review faces</span><span class="pp-lbl-short">Review</span></button><button type="button" class="btn" data-act="addperson"><span class="pp-lbl-long">Add a person</span><span class="pp-lbl-short">+ Person</span></button><button type="button" class="btn" data-act="addpet"><span class="pp-lbl-long">Add a pet</span><span class="pp-lbl-short">+ Pet</span></button></div>';
		page.innerHTML = `<div class="ctx">${inlineHead}${tabsHtml("people")}<div class="meta" data-meta>&nbsp;</div></div>`;
		const slots = [
			["me", everyone.meEl],
			["same", samePerson.el],
			["who", whoIsThis.el],
			["isthis", isThis.el],
			["animals", animals.el],
			["family", family.el],
			["circles", circles.el],
			["aside", setAside.el],
			["birthdays", birthdays.el],
			["places", places.el],
			["everyone", everyone.el],
			["pets", pets.el],
		];
		for (const [name, slot] of slots) slot.setAttribute("data-pp-slot", name);
		page.append(...slots.map(([, slot]) => slot));
		syncPeopleHeader(index.meta()?.naming ?? lastNaming);
		peopleSearchMode = {
			placeholder: "Search people or library…",
			onInput(text) {
				const trimmed = String(text ?? "").trim();
				page.classList.toggle("pp-searching", trimmed.length > 0);
				everyone.setQuery(text);
			},
			onClear() {
				page.classList.remove("pp-searching");
				everyone.setQuery("");
			},
			localRows(text) {
				const matches = index.search(text, { limit: 6, hiddenExact: true }).map((person) => ({
					kind: "local",
					chipTag: "Person",
					label: person.name,
					count: person.photoCount,
					nodeId: `person:${person.id}`,
					path: pagePath(person),
				}));
				if (text.length >= 2) matches.push({ kind: "librarySearch", text });
				return matches;
			},
			onPickLocal(row) {
				if (row?.path) env.go(row.path);
			},
			onSubmit(text) {
				const hit = index.search(text, { limit: 1, hiddenExact: true })[0];
				if (hit) env.go(pagePath(hit));
			},
		};
		context.setSearchMode?.(peopleSearchMode);
		// The counts at the top, the set-aside line and "Which one is you?" follow everyone's names, which follow
		// every change to people while the section is shown, wherever the page is scrolled.
		const fromNames = () => {
			head(index.meta()?.naming);
			everyone.drawMe();
		};
		const stopNames = index.onLoaded(fromNames);
		fromNames();
		follow(everyone.el, () => everyone.load(), PEOPLE_EVENTS, peopleMatter, LONG_LIST_PACE);
		follow(samePerson.el, () => samePerson.load(), PEOPLE_EVENTS, samePersonMatter);
		follow(whoIsThis.el, () => whoIsThis.load(), PEOPLE_EVENTS, peopleMatter, LONG_LIST_PACE);
		follow(isThis.el, () => isThis.load(), PEOPLE_EVENTS, peopleMatter, LONG_LIST_PACE);
		// Animals' faces are faces of the people engine: their groups follow the people's changes as people's do.
		follow(animals.el, () => animals.load(), PEOPLE_EVENTS, peopleMatter, LONG_LIST_PACE);
		follow(family.el, () => family.load(), PEOPLE_EVENTS, familyMatter, LONG_LIST_PACE);
		// The pets also follow the photos put with them after an import.
		follow(pets.el, () => pets.load(), PETS_EVENTS, petsMatter, LONG_LIST_PACE);
		follow(places.el, () => places.load(), PLACES_EVENTS, placesMatter, LONG_LIST_PACE);
		view = {
			syncChrome() {
				syncPeopleHeader(index.meta()?.naming ?? lastNaming);
				context.setSearchMode?.(peopleSearchMode);
			},
			destroy: () => {
				clearPeopleSearch();
				activeEveryone = null;
				peopleSearchMode = null;
				stopNames();
				family.destroy();
				circles.destroy();
				everyone.destroy();
				pets.destroy();
				samePerson.destroy();
				whoIsThis.destroy();
				animals.destroy();
				isThis.destroy();
				places.destroy();
				birthdays.destroy();
			},
		};
		everyone.load();
		birthdays.load();
		samePerson.load();
		whoIsThis.load();
		isThis.load();
		animals.load();
		family.load();
		pets.load();
		places.load();
	}

	/** The tab "Who you're with": it reads again when people change while it is shown. */
	function showWith(initialMode = null) {
		index.load();
		context.setSearchMode?.(null);
		if (hasShellHeader) context.setHeader({ title: "People" });
		page.innerHTML = `<div class="ctx">${hasShellHeader ? "" : '<div class="ctx-row"><h1>People</h1></div>'}${tabsHtml("with")}</div>`;
		const withPage = createWithPage(page, env, { initialMode });
		view = {
			...withPage,
			syncChrome() {
				context.setSearchMode?.(null);
				if (hasShellHeader) context.setHeader({ title: "People" });
			},
		};
		follow(withPage.el, () => withPage.load(), PEOPLE_EVENTS, peopleMatter, LONG_LIST_PACE);
		withPage.load();
	}

	/** A pet's page: the person page of kind "animal". */
	function showPet(petId, tab) {
		context.setSearchMode?.(null);
		view = createPersonPage(page, env, petId, { tab, kind: "animal" });
		const pet = view;
		follow(page, () => pet.refresh(), PETS_EVENTS, petsMatter, LONG_LIST_PACE);
	}

	function showPerson(personId, tab, focus) {
		context.setSearchMode?.(null);
		view = createPersonPage(page, env, personId, { tab, focus });
		const person = view;
		follow(page, () => person.refresh(), PEOPLE_EVENTS, peopleMatter, LONG_LIST_PACE);
	}

	page.addEventListener("click", (event) => {
		const link = event.target.closest("a[data-go]");
		if (link && !event.metaKey && !event.ctrlKey && !event.shiftKey && event.button === 0) {
			event.preventDefault();
			env.go(link.dataset.go);
		} else if (event.target.closest('[data-act="reviewfaces"]')) {
			reviewFaces();
		} else if (event.target.closest('[data-act="addperson"]')) {
			addPerson();
		} else if (event.target.closest('[data-act="addpet"]')) {
			addPet();
		}
	});

	return {
		show(route) {
			inSight = true;
			names.show();
			// /people/pets/<id> is a pet's page; a person is /people/<id>.
			const petId = route.rest[0] === "pets" ? route.rest[1] ?? null : null;
			const [first] = route.rest;
			const personId = first === "pets" ? null : first;
			// Names are needed by the pickers and by the people a page names; read them once, then on changes.
			if ((personId || petId) && personId !== "with" && index.all().length === 0) index.load();
			const tab = route.params.get("tab");
			const focus = route.params.get("focus");
			const requestedMode = route.params.get("mode");
			const withTab = personId === "with";
			const key = withTab ? "with" : petId ? `pet:${petId}` : personId ? `person:${personId}` : "people";
			if (petId && shown === key && view?.setTab) {
				view.syncChrome?.();
				view.setTab(tab);
				for (const part of parts) seen ? seen.observe(part.el) : part.live.show();
				return;
			}
			if (personId && !withTab && shown === key && view?.setTab) {
				view.syncChrome?.();
				view.setTab(tab, focus);
				for (const part of parts) seen ? seen.observe(part.el) : part.live.show();
				return;
			}
			if (shown === key && (!(personId || petId) || withTab)) {
				view?.syncChrome?.();
				if (withTab && requestedMode) view?.setMode?.(requestedMode);
				// Back on the page: the parts in sight catch up on what changed while it was away.
				for (const part of parts) seen ? seen.observe(part.el) : part.live.show();
				return;
			}
			leave();
			shown = key;
			if (withTab) showWith(requestedMode);
			else if (petId) showPet(petId, tab);
			else if (personId) showPerson(personId, tab, focus);
			else showPeople();
			host.closest(".area-host")?.scrollTo?.({ top: 0 });
		},
		hide() {
			inSight = false;
			clearPeopleSearch();
			document.body?.classList?.remove("mob-hide-tb-title");
			names.hide();
			seen?.disconnect();
			for (const part of parts) part.live.hide();
		},
	};
}
