// One person's page: who they are to you, how long they have been in photos, and three tabs: Photos (their
// life line, who they are often with, where), About (everything that can be said about them, all of it
// editable) and Faces (the faces that may be them, then the faces named as them, the doubtful ones first). Their
// photos open in the Library. A pet's page (kind "animal") is the same page: its facts say its species, age and who it
// belongs to, its photos are those of the pet selection, and its About tab holds what can be said about a pet.
import { withBasePath } from "../engine/base-path.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { patchHtml } from "../ui/patch.mjs";
import { dateText, lifeText, pagePath, relName, yearsText } from "./model.mjs";
import { collapseHomeChips, livesAt, livesAtText, metaText, photosView, soonestDate } from "./person-facts.mjs";
import { speciesLabel } from "./pets-model.mjs";
import { createAboutTab } from "./person-about.mjs";
import { createFacesTab } from "./person-faces.mjs";
import { createPhotosTab } from "./person-photos.mjs";

const TABS = ["photos", "about", "faces"];

/**
 * @param {HTMLElement} page
 * @param {import("./people-page.mjs").Env} env
 * @param {string} personId
 * @param {{ tab?: string | null, focus?: string | null, kind?: "person" | "animal" }} [start]  the tab asked for (none:
 *   Photos when they have photos, else About), a field of the About tab to put the cursor in, and whether the page is a
 *   person's or a pet's
 */
export function createPersonPage(page, env, personId, { tab = null, focus = null, kind = "person" } = {}) {
	const { people, index, pictures, context } = env;
	let person = null;
	let current = TABS.includes(tab) ? tab : null;
	let tabs = {};
	let closed = false;
	let placesExpanded = false;
	const animal = kind === "animal";
	const hasShellHeader = typeof context.setHeader === "function";
	const path = pagePath({ id: personId, kind });
	const tabPath = (name) => `${path}?tab=${name}`;
	const placesListId = `pp-places-more-${String(personId).replace(/[^a-zA-Z0-9_-]/g, "_")}`;
	let headObserver = null;
	let observedHead = null;

	function observeHero(force = false) {
		if (closed || typeof IntersectionObserver !== "function") return;
		const hero = page.querySelector(".pp-phead");
		if (!hero) return;
		if (!force && hero === observedHead) return;
		headObserver?.disconnect();
		observedHead = hero;
		const root = page.closest?.(".area-host") ?? null;
		headObserver = new IntersectionObserver((entries) => {
			if (closed) return;
			const entry = entries.at(-1);
			if (!entry) return;
			document.body?.classList?.toggle("mob-hide-tb-title", Boolean(entry.isIntersecting));
		}, { root, threshold: 0.05 });
		headObserver.observe(hero);
	}

	function syncHeaderTitle() {
		if (!hasShellHeader) return;
		const title = person?.name || index.get(personId)?.name || (animal ? "Pet" : "Person");
		context.setHeader({ title, back: { label: "People", path: "/people" } });
	}
	function syncChrome() {
		syncHeaderTitle();
		observeHero(true);
	}
	syncHeaderTitle();

	/** What the tabs share: the person as last read, and how to change something and read it again. */
	const shared = {
		env,
		get person() { return person; },
		get id() { return personId; },
		/** "person", or "animal" for a pet. */
		kind,
		first: () => person?.shortName || person?.name || "them",
		/** Reads the person again and lets the tab draw what changed. */
		async reload() {
			try {
				person = await people.person(personId, `person-page:${personId}`);
				// A hidden person's own page is where their photos are looked at on purpose: blurred, not left out.
				if (person?.hidden) page.dataset.unveiled = "";
				else delete page.dataset.unveiled;
			} catch (error) {
				if (error?.name === "AbortError" || closed) return;
				if (error.status === 404) {
					env.say(animal ? "Pet not found." : "Person not found.");
					env.go("/people");
					return;
				}
				env.say(animal ? `Could not load the pet. ${error.message}` : `Could not load ${shared.first()}. ${error.message}`);
				return;
			}
			header();
			tabs[current]?.render();
		},
		/**
		 * Runs a change, tells what happened with an Undo, and reads the person again. When the engine refuses it, the
		 * page says the change was not saved and shows the stored values again.
		 * @param {() => Promise<{ changeSetId?: string }>} work
		 * @param {string | ((answer: object) => string)} message
		 * @param {{ leaves?: boolean, quiet?: boolean, goTo?: string, undoTo?: string }} [options]  leaves: the change takes
		 *   the person away, so the People page follows; goTo: another page follows instead; undoTo: the page that follows
		 *   the Undo; quiet: what changed already shows where it was made, so there is no notice
		 */
		async write(work, message, { leaves = false, quiet = false, goTo = null, undoTo = null, group = null } = {}) {
			try {
				const answer = await work();
				if (!quiet) {
					const undoGroup = group ?? answer?.group ?? null;
					const undoFn = undoGroup
						? () => people.undoGroup(undoGroup, "person_page")
						: answer?.changeSetId
							? () => people.undo(answer.changeSetId, "person_page")
							: null;
					env.say(typeof message === "function" ? message(answer) : message, undoFn ? async () => {
						await undoFn();
						if (undoTo) env.go(undoTo);
						else if (!leaves && !goTo) await shared.reload();
						index.load();
					} : null);
				}
				index.load();
				if (goTo) env.go(goTo);
				else if (leaves) env.go("/people");
				else await shared.reload();
				return answer;
			} catch (error) {
				env.say(`Not saved. ${error.message}`);
				await shared.reload();
				return null;
			}
		},
		/**
		 * Shows the photos of the person, narrowed by filter choices when given. A pet's are the Library's pet selection,
		 * which the Library's pet tools then work on.
		 */
		showPhotos: (selections, suffix, extraScope = null) => {
			const view = photosView(personId, kind);
			return context.showPhotos({
				scope: extraScope ? { ...view.scope, ...extraScope } : view.scope,
				selections: selections ?? view.selections,
				title: suffix ? `${person.name} · ${suffix}` : person.name,
				from: { label: person.name, path },
				...(animal ? { pet: { id: personId, name: person.name } } : {}),
			});
		},
		goTab: (name) => env.go(tabPath(name)),
	};

	/** The facts under the name: for a person how they are to you, age, home and the next day that matters. */
	function personFacts() {
		const relation = person.isMe ? "You" : person.relationToMe?.kind ? `Your ${relName(person.relationToMe.kind, person.sex).toLowerCase()}` : "";
		const home = livesAt(person);
		const items = [
			[relation, ""],
			[lifeText(person), ""],
			[home ? livesAtText(home) : "", "pp-fact-home"],
			[soonestDate(person, (id) => index.get(id)?.name), ""],
		];
		return items.filter(([text]) => text).map(([text, cls]) => `<span${cls ? ` class="${cls}"` : ""}>${esc(text)}</span>`).join("");
	}

	/** A pet's facts: "Cat · 5 years old · Belongs to Kari", each owner a link to their page. */
	function petFacts() {
		const owners = (person.owners ?? []).map((owner) => {
			const to = pagePath({ id: owner.personId });
			return `<a href="${esc(withBasePath(to))}" data-go="${esc(to)}">${esc(owner.shortName || owner.name)}</a>`;
		}).join(", ");
		const words = [speciesLabel(person.species) || person.speciesLabel, lifeText(person), person.died ? `Died ${dateText(person.died)}` : ""].filter((text, at, all) => text && all.indexOf(text) === at).map((text) => `<span>${esc(text)}</span>`).join("");
		return words + (owners ? `<span class="pp-fact-owners">Belongs to ${owners}</span>` : "");
	}

	function homeChipHtml(chip, extraClass = "") {
		const cls = extraClass ? `pp-homechip ${extraClass}` : "pp-homechip";
		return `<button type="button" class="${cls}" data-home="${esc(chip.id)}">${esc([chip.name, chip.period].filter(Boolean).join(" · "))}</button>`;
	}

	function homeChipsSectionHtml() {
		if (animal || current !== "photos") return "";
		const { primary, more } = collapseHomeChips(person);
		if (!primary) return "";
		if (more.length === 0) {
			return `<div class="pp-homechips" role="group" aria-label="Places they have lived">${homeChipHtml(primary, "pp-homechip-primary")}</div>`;
		}
		const moreCount = more.length;
		const toggleLabel = placesExpanded
			? "Less ▴"
			: `+${fmt(moreCount)} more ${moreCount === 1 ? "place" : "places"} ▾`;
		return `<div class="pp-homechips ${placesExpanded ? "is-expanded" : "is-collapsed"}" role="group" aria-label="Places they have lived">`
			+ `<div class="pp-homechips-row">${homeChipHtml(primary, "pp-homechip-primary")}`
			+ `<button type="button" class="pp-homechip-toggle" data-toggle-places data-testid="person-places-toggle" aria-expanded="${placesExpanded}" aria-controls="${esc(placesListId)}">${esc(toggleLabel)}</button></div>`
			+ `<div class="pp-homechips-more" id="${esc(placesListId)}" data-places-more${placesExpanded ? "" : " hidden"}>${more.map((chip) => homeChipHtml(chip)).join("")}</div>`
			+ "</div>";
	}

	function header() {
		if (!person) return;
		syncHeaderTitle();
		const facts = animal ? petFacts() : personFacts();
		const counts = metaText(person, { years: yearsText(person.firstYear, person.lastYear), fmt });
		const chipsHtml = homeChipsSectionHtml();
		const faces = person.faceCounts?.faceTiles ?? 0;
		const look = person.faceCounts?.lookAgainTiles ?? 0;
		const tabButton = (key, label, more) => `<button type="button" role="tab" data-tab="${key}" aria-selected="${current === key}" class="${current === key ? "on" : ""}">${label}${more ? ` <span>${esc(more)}</span>` : ""}</button>`;
		const backHtml = hasShellHeader ? "" : `<a class="pp-back" href="${esc(withBasePath("/people"))}" data-go="/people">‹ People</a>`;
		const nameTag = hasShellHeader ? "h2" : "h1";
		const avatarHtml = pictures.avatar(person, 8, "pp-big");
		const portraitItemId = person.portrait?.minnexItemId ?? null;
		const avatarBlock = portraitItemId
			? `<button type="button" class="pp-avatar-btn" data-open-portrait="${esc(portraitItemId)}" aria-label="View portrait photo" title="View portrait photo">${avatarHtml}</button>`
			: avatarHtml;
		patchHtml(page.querySelector("[data-head]"), `${backHtml}`
			+ `<div class="pp-phead">${avatarBlock}<div class="pp-pid"><${nameTag}>${esc(person.name || "Unnamed")}</${nameTag}>`
			+ `${facts ? `<p class="pp-facts">${facts}</p>` : ""}<p class="pp-meta">${esc(counts)}</p></div></div>`
			+ `${chipsHtml}`
			+ `${suggestBar()}`
			+ `<nav class="seg pp-tabs" role="tablist" aria-label="${esc(person.name)}">${tabButton("photos", "Photos", person.photoCount ? fmt(person.photoCount) : "")}${tabButton("about", "About")}${tabButton("faces", "Faces", faces ? `${fmt(faces)}${look ? ` · ${fmt(look)} to review` : ""}` : "")}</nav>`);
		observeHero();
	}

	// Faces that may be them: the bar says how many, and opens the Faces tab, whose first band holds them. On the Faces
	// tab itself that band takes its place. The photos it counts are those they are not in yet: faces that may be them
	// can also be in photos the files tag them in.
	function suggestBar() {
		const faces = person.faceCounts?.suggestedFaces ?? 0;
		const photos = person.faceCounts?.suggestedItems ?? 0;
		if (!faces || current === "faces") return "";
		const first = shared.first();
		const lines = photos > 0
			? `<b>${fmt(photos)} more ${photos === 1 ? "photo" : "photos"} may have ${esc(first)} in ${photos === 1 ? "it" : "them"}</b><small>${fmt(faces)} ${faces === 1 ? "face looks" : "faces look"} like ${esc(first)}</small>`
			: `<b>${fmt(faces)} ${faces === 1 ? "face" : "faces"} may be ${esc(first)}</b><small>in photos tagged with ${esc(first)}</small>`;
		const facesTab = tabPath("faces");
		return `<a class="pp-suggestbar" href="${esc(withBasePath(facesTab))}" data-go="${esc(facesTab)}"><span>${lines}</span><span class="pp-suggestgo">Review</span></a>`;
	}

	function showTab(name, field = null) {
		// Leaving a tab releases transient state (chosen faces, year scrubber, etc.).
		if (current && current !== name) tabs[current]?.leave?.();
		current = name;
		for (const key of TABS) tabs[key].el.hidden = key !== name;
		header();
		tabs[name].render();
		if (field) tabs[name].focusField?.(field);
	}

	page.innerHTML = '<div class="pp-person"><div data-head></div><div data-body></div></div>';
	const body = page.querySelector("[data-body]");
	tabs = { photos: createPhotosTab(shared), about: createAboutTab(shared), faces: createFacesTab(shared) };
	for (const key of TABS) {
		tabs[key].el.hidden = true;
		body.append(tabs[key].el);
	}

	page.querySelector(".pp-person").addEventListener("click", (event) => {
		const portraitBtn = event.target.closest("[data-open-portrait]");
		if (portraitBtn) {
			const itemId = portraitBtn.dataset.openPortrait;
			if (itemId && typeof context.openPhoto === "function") {
				context.openPhoto(itemId, { sequence: [itemId] });
			}
			return;
		}
		const togglePlaces = event.target.closest("[data-toggle-places]");
		if (togglePlaces) {
			placesExpanded = !placesExpanded;
			header();
			return;
		}
		const chip = event.target.closest("[data-home]");
		if (chip) {
			context.showFilters({ home: { selected: [`home:home:${chip.dataset.home}`], excluded: [] } });
			return;
		}
		const button = event.target.closest("[data-tab]");
		if (button && button.dataset.tab !== current) shared.goTab(button.dataset.tab);
	});

	/** The tab a person opens on when none is asked for: Photos when they have photos, else About. */
	const defaultTab = () => (person?.photoCount ? "photos" : "about");

	shared.reload().then(() => {
		if (person && !closed) showTab(current ?? defaultTab(), focus);
	});

	return {
		syncChrome,
		/** Another tab of the same person; none asked for is the default one. */
		setTab(name, field = null) {
			if (!person) return;
			const next = TABS.includes(name) ? name : defaultTab();
			if (next !== current || field) showTab(next, field);
		},
		/** The change events of the engine: the person and the tab read what they show again. */
		refresh: () => shared.reload(),
		destroy() {
			closed = true;
			headObserver?.disconnect();
			headObserver = null;
			observedHead = null;
			document.body?.classList?.remove("mob-hide-tb-title");
			if (current) tabs[current]?.leave?.();
			for (const tabView of Object.values(tabs)) tabView.destroy?.();
		},
	};
}
