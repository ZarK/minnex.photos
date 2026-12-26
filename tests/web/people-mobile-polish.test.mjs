import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";
import {
	FACE_COL_BUCKETS,
	clampFaceCols,
	faceColBucket,
	readFaceCols,
	writeFaceCols,
} from "../../apps/web/src/people/faces-model.mjs";
import {
	computePeopleSectionCounts,
	normalizePeopleSection,
	peopleSectionPills,
	visibleSlotsForSection,
} from "../../apps/web/src/people/people-sections.mjs";
import { collapseHomeChips } from "../../apps/web/src/people/person-facts.mjs";

const settle = async (rounds = 25) => {
	for (let n = 0; n < rounds; n++) await new Promise((resolve) => setImmediate(resolve));
};

function makeStorage() {
	const map = new Map();
	return {
		getItem: (k) => (map.has(k) ? map.get(k) : null),
		setItem: (k, v) => { map.set(k, String(v)); },
		removeItem: (k) => { map.delete(k); },
		clear: () => { map.clear(); },
		_map: map,
	};
}

function installTestGlobals({ width = 1280, height = 900 } = {}) {
	const body = installDocument();
	body.classList ??= (() => {
		const set = new Set();
		return {
			add(...names) { for (const n of names) set.add(n); },
			remove(...names) { for (const n of names) set.delete(n); },
			contains: (n) => set.has(n),
			toggle(n, force) {
				const on = force === undefined ? !set.has(n) : Boolean(force);
				if (on) set.add(n);
				else set.delete(n);
				return on;
			},
		};
	})();
	document.head ??= document.createElement("head");
	const styles = document.createElement("link");
	styles.setAttribute("href", "/people/people.css");
	styles.sheet = {};
	body.append(styles);

	globalThis.window ??= globalThis;
	globalThis.innerWidth = width;
	globalThis.innerHeight = height;
	globalThis.addEventListener ??= () => {};
	globalThis.removeEventListener ??= () => {};
	globalThis.requestAnimationFrame = (fn) => setImmediate(fn);
	globalThis.cancelAnimationFrame = () => {};
	globalThis.getComputedStyle = () => ({ gridTemplateColumns: "150px 150px 150px", rowGap: "12px", fontSize: "16px" });
	globalThis.ResizeObserver = class {
		observe() {}
		unobserve() {}
		disconnect() {}
	};
	globalThis.IntersectionObserver = class {
		observe() {}
		unobserve() {}
		disconnect() {}
	};
	globalThis.Image = class {
		set src(_val) {
			this.naturalWidth = 1200;
			this.naturalHeight = 800;
			setImmediate(() => this.onload?.());
		}
	};
	const elemProto = Object.getPrototypeOf(document.createElement("div"));
	Object.defineProperty(elemProto, "offsetHeight", { value: 140, configurable: true, writable: true });
	elemProto.getBoundingClientRect ??= () => ({ top: 0, height: 800, left: 0, width: width });
	return body;
}

// ---------- 1. People 2nd-level section navigation ----------

test("people-sections pure helpers normalize keys, filter slots, hide empty Pets, and aggregate live Review badge counts", () => {
	assert.equal(normalizePeopleSection(null), "all");
	assert.equal(normalizePeopleSection("unknown"), "all");
	assert.equal(normalizePeopleSection("Review"), "review");
	assert.equal(normalizePeopleSection("family"), "family");

	assert.equal(visibleSlotsForSection("all").has("everyone"), true);
	assert.equal(visibleSlotsForSection("all").has("who"), true);
	assert.equal(visibleSlotsForSection("people").has("everyone"), true);
	assert.equal(visibleSlotsForSection("people").has("who"), false);
	assert.equal(visibleSlotsForSection("pets").has("pets"), true);
	assert.equal(visibleSlotsForSection("pets").has("everyone"), false);
	assert.equal(visibleSlotsForSection("family").has("family"), true);
	assert.equal(visibleSlotsForSection("family").has("circles"), true);
	assert.equal(visibleSlotsForSection("family").has("who"), false);
	assert.equal(visibleSlotsForSection("review").has("who"), true);
	assert.equal(visibleSlotsForSection("review").has("same"), true);
	assert.equal(visibleSlotsForSection("review").has("isthis"), true);
	assert.equal(visibleSlotsForSection("review").has("animals"), true);
	assert.equal(visibleSlotsForSection("review").has("everyone"), false);

	const counts = computePeopleSectionCounts({
		naming: { people: 42, recurringGroups: 5, facesToConfirm: 8, samePerson: 2 },
		petsCount: 0,
		sameCount: 3,
		whoCount: 4,
		animalWhoCount: 1,
		isThisCount: 2,
		familySuggestCount: 6,
	});
	assert.deepEqual(counts, { people: 42, pets: 0, family: 6, review: 10 });

	// Pets pill hidden when pets === 0 unless activeSection === "pets".
	const noPetsPills = peopleSectionPills("all", counts);
	assert.deepEqual(noPetsPills.map((p) => p.key), ["all", "people", "family", "review"]);
	assert.equal(noPetsPills.find((p) => p.key === "review").badge, true);
	assert.equal(noPetsPills.find((p) => p.key === "review").count, 10);

	const withPetsPills = peopleSectionPills("review", { ...counts, pets: 2 });
	assert.deepEqual(withPetsPills.map((p) => p.key), ["all", "people", "pets", "family", "review"]);
	assert.equal(withPetsPills.find((p) => p.key === "pets").count, 2);
	assert.equal(withPetsPills.find((p) => p.key === "review").active, true);
});

test("People page renders sticky 2nd-level section pills with enhanceHorizontalScroll, live counts, and instant tab filtering", async () => {
	const body = installTestGlobals({ width: 390, height: 844 });
	const host = document.createElement("div");
	body.replaceChildren(host);

	const { mount } = await import("../../apps/web/src/people/people-page.mjs");
	const client = {
		get: async (path) => {
			const url = new URL(path, "http://engine");
			if (url.pathname === "/people" && url.searchParams.get("kind") === "animal") {
				return {
					people: [{ id: "pet1", name: "Mimi", kind: "animal", species: "cat", photoCount: 4 }],
					page: { total: 1 },
				};
			}
			if (url.pathname === "/people") {
				return {
					naming: { people: 2, recurringGroups: 1, facesToConfirm: 0, samePerson: 1, automaticNaming: "on" },
					chips: [{ circle: "All", count: 2 }],
					groups: { noPhotos: 0, hidden: 0 },
					people: [
						{ id: "p1", name: "Anna Berg", photoCount: 10, isMe: true },
						{ id: "p2", name: "Bo Dahl", photoCount: 5 },
					],
					page: { total: 2 },
				};
			}
			if (url.pathname === "/people/unknown-groups") return { recurring: 1, oneDay: 0, keys: [{ groupId: "g1", tag: "t1" }], tag: "tag1" };
			if (url.pathname === "/people/same-person") return { total: 1, pairs: [], pending: false };
			if (url.pathname === "/people/suggested") return { total: 0, people: [], totals: { person: 0, animal: 0 } };
			if (url.pathname === "/people/family-tree") return { nodes: [], edges: [], conflicts: [] };
			if (url.pathname === "/people/family-suggestions") return { suggestions: [] };
			if (url.pathname === "/people/household-suggestions") return { suggestions: [] };
			if (url.pathname === "/places/people-go" || url.pathname === "/people/places") return { places: [], total: 0 };
			if (url.pathname === "/people/contacts/birthdays" || url.pathname === "/people/birthdays") return { configured: false, offers: [], pending: false };
			return { suggestions: [], pairs: [], people: [], places: [], nodes: [], edges: [], conflicts: [] };
		},
		post: async (path) => (path === "/people/unknown-groups/cards" ? { groups: [{ groupId: "g1", tag: "t1", tiles: [], days: 3, photos: 4 }] } : {}),
	};
	const context = {
		engine: {
			client,
			events: { on: () => () => {} },
			items: { thumbnailUrl: (id) => `/thumb/${id}` },
			library: { picks: async () => ({ count: 0, tiles: [] }) },
		},
		status() {},
		go() {},
	};

	const pageApi = mount(host, context);
	pageApi.show({ rest: [], params: new URLSearchParams() });
	await settle(30);

	const secNav = host.querySelector("[data-pp-secnav]");
	assert.ok(secNav, "second-level section pill bar is mounted");
	assert.equal(secNav.classList.contains("hscroll-track"), true, "section pill bar is enhanced with enhanceHorizontalScroll");
	assert.ok(secNav.parentElement?.classList?.contains("hscroll-wrap"), "section pill bar sits inside .hscroll-wrap");
	assert.ok(secNav.parentElement.querySelector(".hscroll-edge-l"), "left pan chevron mounted");
	assert.ok(secNav.parentElement.querySelector(".hscroll-edge-r"), "right pan chevron mounted");

	const keys = [...secNav.querySelectorAll("[data-pp-section]")].map((b) => b.dataset.ppSection);
	assert.deepEqual(keys, ["all", "people", "pets", "family", "review"], "all 5 pills appear when pets exist");
	const reviewPill = secNav.querySelector('[data-pp-section="review"]');
	assert.ok(reviewPill.querySelector(".pp-secnav-count.is-badge"), "Review pill shows live badge count");

	// Switch to Review -> shows review slots, hides Everyone & Pets & Family.
	await click(reviewPill);
	assert.equal(host.querySelector('[data-pp-slot="who"]').hidden, false);
	assert.equal(host.querySelector('[data-pp-slot="same"]').hidden, false);
	assert.equal(host.querySelector('[data-pp-slot="everyone"]').hidden, true);
	assert.equal(host.querySelector('[data-pp-slot="pets"]').hidden, true);
	assert.equal(host.querySelector('[data-pp-slot="family"]').hidden, true);

	// Switch to Family & circles -> shows family & circles, hides review & everyone.
	await click(secNav.querySelector('[data-pp-section="family"]'));
	assert.equal(host.querySelector('[data-pp-slot="family"]').hidden, false);
	assert.equal(host.querySelector('[data-pp-slot="circles"]').hidden, false);
	assert.equal(host.querySelector('[data-pp-slot="who"]').hidden, true);
	assert.equal(host.querySelector('[data-pp-slot="everyone"]').hidden, true);

	// Switch to Pets -> shows only pets slot.
	await click(secNav.querySelector('[data-pp-section="pets"]'));
	assert.equal(host.querySelector('[data-pp-slot="pets"]').hidden, false);
	assert.equal(host.querySelector('[data-pp-slot="everyone"]').hidden, true);

	// Switch via URL ?section=people -> activates People section cleanly.
	pageApi.show({ rest: [], params: new URLSearchParams("section=people") });
	assert.equal(host.querySelector('[data-pp-slot="everyone"]').hidden, false);
	assert.equal(host.querySelector('[data-pp-slot="who"]').hidden, true);
	assert.equal(secNav.querySelector('[data-pp-section="people"]').getAttribute("aria-selected"), "true");

	pageApi.hide();
});

// ---------- 2. Check Faces / "Who is in this photo?" mobile layout & close button hygiene ----------

test("Check Faces renders crisp SVG close button, zoomed active face crop with Zoom toggle, compact suggestions with More expansion, and mobile face-first CSS", async () => {
	const body = installTestGlobals({ width: 390, height: 844 });
	body.classList.add("mobile");

	const { openPhotoFaces } = await import("../../apps/web/src/people/photo-faces.mjs");
	const peopleList = [
		{ id: "p1", name: "Anna Berg", shortName: "Anna", photoCount: 12 },
		{ id: "p2", name: "Bo Dahl", shortName: "Bo", photoCount: 10 },
		{ id: "p3", name: "Cato Lien", shortName: "Cato", photoCount: 8 },
		{ id: "p4", name: "Dina Sol", shortName: "Dina", photoCount: 7 },
		{ id: "p5", name: "Erik Holm", shortName: "Erik", photoCount: 5 },
	];
	const client = {
		get: async (path) => {
			const url = new URL(path, "http://engine");
			if (url.pathname === "/people") return { naming: {}, chips: [], groups: {}, people: peopleList, page: { total: peopleList.length } };
			if (url.pathname === "/minnex-items/m1/faces") {
				return {
					faces: [
						{ faceId: "f1", number: 1, kind: "person", box: [0.3, 0.4, 0.2, 0.25], owner: null },
						{ faceId: "f2", number: 2, kind: "person", box: [0.7, 0.4, 0.2, 0.25], owner: null },
					],
					unnamed: ["f1", "f2"],
					collage: false,
					people: [],
				};
			}
			return {};
		},
		post: async (path) => (path === "/people/candidates"
			? { candidates: peopleList.map((p) => ({ personId: p.id, name: p.name, reasons: [{ kind: "looks_alike" }] })) }
			: { changeSetId: "cs1" }),
	};
	const context = {
		engine: { client, events: { on: () => () => {} }, items: { thumbnailUrl: (id) => `/thumb/${id}` } },
		status() {},
		go() {},
	};

	assert.equal(await openPhotoFaces(context, "m1"), true);
	await settle();

	const sheet = body.querySelector(".pp-photofaces");
	assert.ok(sheet);

	// Close button uses clean SVG glyph with no colliding text/question mark.
	const closeBtn = sheet.querySelector(".app-modal-x");
	assert.ok(closeBtn.querySelector("svg"), "close button renders a crisp vector SVG");
	assert.doesNotMatch(closeBtn.textContent, /\?/, "close button contains no stray question mark");

	// Active face crop & Zoom toggle appear in view.
	const focusBox = sheet.querySelector("[data-pf-focus]");
	assert.equal(focusBox.hidden, false);
	assert.equal(sheet.querySelector("[data-pf-crop-label]").textContent, "Face 1");
	assert.ok(sheet.querySelector("[data-pf-crop] img"), "active face crop image is rendered");

	const zoomBtn = sheet.querySelector('[data-testid="photo-faces-zoom-toggle"]');
	assert.equal(zoomBtn.getAttribute("aria-pressed"), "false");
	assert.equal(sheet.querySelector("[data-pf-zoom-label]").textContent, "Zoom");
	await click(zoomBtn);
	assert.equal(sheet.classList.contains("is-zoomed"), true, "tapping Zoom activates zoomed close-up mode");
	assert.equal(zoomBtn.getAttribute("aria-pressed"), "true");
	assert.equal(sheet.querySelector("[data-pf-zoom-label]").textContent, "Full photo");
	await click(zoomBtn);
	assert.equal(sheet.classList.contains("is-zoomed"), false, "tapping again returns to photo+crop view");

	// Compact suggestions start collapsed with More (2) trigger for 5 candidates; horizontal scroll affordance is attached.
	assert.equal(sheet.classList.contains("is-hints-compact"), true);
	const res = sheet.querySelector("[data-picker] .pp-res");
	assert.equal(res.classList.contains("hscroll-track"), true, "suggestion pills strip uses enhanceHorizontalScroll");
	const moreBtn = sheet.querySelector('[data-act="more-suggestions"]');
	assert.equal(moreBtn.hidden, false);
	assert.equal(moreBtn.textContent, "More (2)");

	// Tapping More expands full list; switching to Face 2 collapses back cleanly.
	await click(moreBtn);
	assert.equal(sheet.classList.contains("is-hints-compact"), false);
	assert.equal(moreBtn.hidden, true);
	await click(sheet.querySelector('button.pp-pf-box[data-face="f2"]'));
	await settle();
	assert.equal(sheet.querySelector("[data-pf-crop-label]").textContent, "Face 2");
	assert.equal(sheet.classList.contains("is-hints-compact"), true, "switching faces resets compact suggestions");

	// Typing in the picker immediately expands the filtered list.
	const input = sheet.querySelector("[data-picker] input");
	input.value = "Er";
	for (const fn of input.listeners.get("input") ?? []) fn({ target: input });
	assert.equal(sheet.classList.contains("is-hints-compact"), false, "typing immediately expands filtered list");

	// Tiles strip uses horizontal scroll affordance when multiple faces exist.
	assert.equal(sheet.querySelector("[data-tiles]").classList.contains("hscroll-track"), true);

	await click(closeBtn);
	assert.equal(body.querySelector(".pp-photofaces"), null, "close button closes the modal cleanly");

	// Verify mobile face-first CSS contract.
	const css = readFileSync(new URL("../../apps/web/src/people/people.css", import.meta.url), "utf8");
	assert.match(css, /body\.mobile \.pp-photofaces \.pp-main\s*\{[^}]*order:\s*-1/);
	assert.match(css, /body\.mobile \.pp-photofaces \.pp-pf-stage\s*\{[^}]*max-height:\s*24vh/);
	assert.match(css, /\.pp-photofaces \.app-modal-x::before,\s*\.pp-photofaces \.app-modal-x::after\s*\{\s*content:\s*none;\s*display:\s*none;\s*\}/);
});

// ---------- 3. Person Places / Residences collapse ----------

test("collapseHomeChips prioritizes active current residence and Person page collapses >1 residence behind +N more places disclosure", async () => {
	const now = new Date(2026, 8, 30);
	const personMulti = {
		id: "p1",
		name: "Anna Berg",
		photoCount: 15,
		homes: [
			{ id: "h1", kind: "home", label: "Old Street 4", stays: [{ id: "s1", personId: "p1", from: "1995-01", to: "2004-06" }] },
			{ id: "h2", kind: "cabin", label: "Mountain Cabin", stays: [{ id: "s2", personId: "p1", from: "2008-05", to: null }] },
			{ id: "h3", kind: "home", label: "Park Road 12", stays: [{ id: "s3", personId: "p1", from: "2012-08", to: null }] },
		],
		statistics: { years: [{ year: 2024, count: 5 }], oftenWith: [], places: [] },
	};
	const collapsed = collapseHomeChips(personMulti, now);
	assert.equal(collapsed.primary.id, "h3", "active current home (livesAt) is chosen as primary residence");
	assert.deepEqual(collapsed.more.map((c) => c.id), ["h1", "h2"]);

	// Single home stays uncollapsed with empty `more`.
	const single = collapseHomeChips({
		id: "p1",
		homes: [{ id: "h1", kind: "home", label: "Solo Flat", stays: [{ id: "s1", personId: "p1", from: "2020-01", to: null }] }],
	}, now);
	assert.equal(single.primary.id, "h1");
	assert.deepEqual(single.more, []);

	// Full Person page DOM test: >1 residences render primary + "+2 more places ▾" pill and expand/collapse on tap.
	const body = installTestGlobals({ width: 390, height: 844 });
	const page = document.createElement("div");
	body.replaceChildren(page);
	const { createPersonPage } = await import("../../apps/web/src/people/person-page.mjs");
	const env = {
		people: { person: async () => personMulti },
		index: { get: () => null, all: () => [], ready: async () => {}, load() {} },
		pictures: { avatar: () => '<span class="pp-av">A</span>', faceImage: (id) => `<img src="/crop/${id}">` },
		context: {
			engine: { items: { thumbnailUrl: (id) => `/thumb/${id}` }, library: { picks: async () => ({ count: 0, tiles: [] }) } },
			showPhotos() {},
			showFilters() {},
			openPhoto() {},
		},
		say() {},
		go() {},
	};
	const personView = createPersonPage(page, env, "p1", { tab: "photos" });
	await settle();

	const primary = page.querySelector(".pp-homechip-primary");
	assert.ok(primary);
	assert.match(primary.textContent, /Park Road 12/);
	const toggle = page.querySelector("[data-toggle-places]");
	assert.ok(toggle, "+N more places disclosure button renders when >1 residence");
	assert.equal(toggle.textContent, "+2 more places ▾");
	assert.equal(toggle.getAttribute("aria-expanded"), "false");
	const moreList = page.querySelector("[data-places-more]");
	assert.equal(moreList.hidden, true, "extra residences start collapsed");

	await click(toggle);
	assert.equal(page.querySelector("[data-toggle-places]").getAttribute("aria-expanded"), "true");
	assert.equal(page.querySelector("[data-toggle-places]").textContent, "Less ▴");
	assert.equal(page.querySelector("[data-places-more]").hidden, false, "extra residences expand on tap");
	assert.equal(page.querySelectorAll("[data-places-more] .pp-homechip").length, 2);

	await click(page.querySelector("[data-toggle-places]"));
	assert.equal(page.querySelector("[data-places-more]").hidden, true, "extra residences collapse again on second tap");

	personView.destroy();
});

// ---------- 4. Person Faces dynamic zoom / faces-per-row per modality ----------

test("Person Faces density model enforces exact modality ranges (1..4 mobile, 1..6 narrow, 2..8 wide) and persists per bucket", () => {
	assert.deepEqual(FACE_COL_BUCKETS.mobile, { min: 1, max: 4, defaultCols: 3 });
	assert.deepEqual(FACE_COL_BUCKETS.narrow, { min: 1, max: 6, defaultCols: 4 });
	assert.deepEqual(FACE_COL_BUCKETS.wide, { min: 2, max: 8, defaultCols: 6 });

	assert.equal(faceColBucket(390), "mobile");
	assert.equal(faceColBucket(719), "mobile");
	assert.equal(faceColBucket(720), "narrow");
	assert.equal(faceColBucket(844), "narrow");
	assert.equal(faceColBucket(1099), "narrow");
	assert.equal(faceColBucket(1100), "wide");
	assert.equal(faceColBucket(1440), "wide");

	assert.equal(clampFaceCols(0, "mobile"), 1);
	assert.equal(clampFaceCols(9, "mobile"), 4);
	assert.equal(clampFaceCols(0, "narrow"), 1);
	assert.equal(clampFaceCols(9, "narrow"), 6);
	assert.equal(clampFaceCols(1, "wide"), 2);
	assert.equal(clampFaceCols(12, "wide"), 8);

	const store = makeStorage();
	assert.equal(readFaceCols("mobile", store), 3);
	assert.equal(readFaceCols("narrow", store), 4);
	assert.equal(readFaceCols("wide", store), 6);

	writeFaceCols("mobile", 1, store);
	writeFaceCols("narrow", 5, store);
	writeFaceCols("wide", 8, store);
	assert.equal(readFaceCols("mobile", store), 1, "mobile bucket persists independently");
	assert.equal(readFaceCols("narrow", store), 5, "narrow bucket persists independently");
	assert.equal(readFaceCols("wide", store), 8, "wide bucket persists independently");
});

test("Person Faces tab toolbar stepper updates --face-cols live per modality and persists across mounts", async () => {
	const store = makeStorage();
	const prevStorage = globalThis.localStorage;
	globalThis.localStorage = store;
	try {
		const body = installTestGlobals({ width: 390, height: 844 });
		body.classList.add("mobile");

		const { createFacesTab } = await import("../../apps/web/src/people/person-faces.mjs");
		const mountFaces = async (width, bodyMode) => {
			globalThis.innerWidth = width;
			body.classList.remove("mobile", "mobile-landscape", "narrow");
			if (bodyMode) body.classList.add(...bodyMode.split(" "));
			const tiles = [
				{ faceId: "f1", minnexItemId: "m1", twins: [], likeness: 0.82, by: "user", band: "sure" },
				{ faceId: "f2", minnexItemId: "m2", twins: [], likeness: 0.78, by: "auto", band: "auto" },
			];
			const shared = {
				id: "p1",
				kind: "person",
				person: { id: "p1", name: "Anna Berg", faceCounts: { suggestedFaces: 0 } },
				first: () => "Anna",
				reload: async () => {},
				write() {},
				env: {
					people: {
						status: async () => ({ loaded: true }),
						suggestions: async () => ({ tiles: [], page: { total: 0 } }),
						facesByBand: async () => ({
							lists: { look: { tiles: [], total: 0 }, maybe: { tiles: [], total: 0 }, auto: { tiles: [tiles[1]], total: 1 }, sure: { tiles: [tiles[0]], total: 1 } },
						}),
						faces: async () => ({ tiles: [], page: { total: 0 } }),
						candidates: async () => ({ candidates: [] }),
					},
					index: { get: () => null, firstNames: () => new Map(), search: () => [], hasName: () => false, load() {} },
					pictures: { faceImage: (id) => `<img src="/crop/${id}">`, avatar: () => "<span>A</span>" },
					say() {},
					go() {},
				},
			};
			const tab = createFacesTab(shared);
			tab.el.clientWidth = width;
			body.replaceChildren(tab.el);
			tab.render();
			await settle();
			return tab;
		};

		// Mobile portrait (<720): default 3/row, can zoom right in to 1/row and out to 4/row.
		const mobileTab = await mountFaces(390, "mobile");
		assert.equal(mobileTab.el.style.getPropertyValue("--face-cols"), "3");
		assert.equal(mobileTab.el.querySelector("[data-face-cols-label]").textContent, "3/row");
		await click(mobileTab.el.querySelector('[data-face-cols-step="-1"]'));
		await click(mobileTab.el.querySelector('[data-face-cols-step="-1"]'));
		assert.equal(mobileTab.el.style.getPropertyValue("--face-cols"), "1");
		assert.equal(mobileTab.el.querySelector("[data-face-cols-label]").textContent, "1/row");
		assert.equal(mobileTab.el.querySelector('[data-face-cols-step="-1"]').disabled, true, "minus disabled at mobile min 1");
		mobileTab.destroy();

		// Re-mounting mobile restores persisted 1/row!
		const mobileReload = await mountFaces(390, "mobile");
		assert.equal(mobileReload.el.style.getPropertyValue("--face-cols"), "1");
		mobileReload.destroy();

		// Tablet / landscape (720–1099): default 4/row, range 1..6.
		const tabletTab = await mountFaces(844, "narrow");
		assert.equal(tabletTab.el.style.getPropertyValue("--face-cols"), "4");
		await click(tabletTab.el.querySelector('[data-face-cols-step="1"]'));
		await click(tabletTab.el.querySelector('[data-face-cols-step="1"]'));
		assert.equal(tabletTab.el.style.getPropertyValue("--face-cols"), "6");
		assert.equal(tabletTab.el.querySelector('[data-face-cols-step="1"]').disabled, true, "plus disabled at tablet max 6");
		tabletTab.destroy();

		// Desktop (>=1100): default 6/row, range 2..8.
		const desktopTab = await mountFaces(1440, "");
		assert.equal(desktopTab.el.style.getPropertyValue("--face-cols"), "6");
		await click(desktopTab.el.querySelector('[data-face-cols-step="1"]'));
		await click(desktopTab.el.querySelector('[data-face-cols-step="1"]'));
		assert.equal(desktopTab.el.style.getPropertyValue("--face-cols"), "8");
		assert.equal(desktopTab.el.querySelector('[data-face-cols-step="1"]').disabled, true, "plus disabled at desktop max 8");
		desktopTab.destroy();
	} finally {
		globalThis.localStorage = prevStorage;
	}
});

// ---------- 5. Horizontal scroll affordances on Person face-per-year strip & Social Circles / Untangle ----------

test("Person face-per-year strip and Social Circles / Untangle wire enhanceHorizontalScroll with hidden native scrollbars", async () => {
	const body = installTestGlobals({ width: 390, height: 844 });
	body.classList.add("mobile");

	// A) Person Photos face-per-year, Often with, and Places horizontal strips.
	const { createPhotosTab } = await import("../../apps/web/src/people/person-photos.mjs");
	const years = Array.from({ length: 12 }, (_, idx) => ({ year: 2014 + idx, count: idx + 1, faceId: `f${idx}` }));
	const companions = {
		p2: { id: "p2", name: "Henrik Holm" },
		p3: { id: "p3", name: "Kari Sol" },
		p4: { id: "p4", name: "Mads Lind" },
	};
	const person = {
		id: "p1",
		name: "Anna Berg",
		photoCount: 78,
		statistics: {
			years,
			oftenWith: [
				{ personId: "p2", count: 42 },
				{ personId: "p3", count: 38 },
				{ personId: "p4", count: 31 },
			],
			places: [
				{ id: "pl1", name: "Oslo, Norway", count: 34 },
				{ id: "pl2", name: "Bergen, Norway", count: 18 },
				{ id: "pl3", name: "Lofoten, Norway", count: 14 },
			],
		},
	};
	const photosTab = createPhotosTab({
		id: "p1",
		person,
		showPhotos() {},
		env: {
			index: { ready: async () => {}, get: (id) => companions[id] ?? null },
			pictures: { faceImage: (id) => `<img src="/crop/${id}">`, avatar: () => '<span class="pp-av">A</span>' },
			context: { engine: { library: { picks: async () => ({ count: 0, tiles: [] }) }, items: { thumbnailUrl: (id) => `/thumb/${id}` } }, openPhoto() {} },
			go() {},
		},
	});
	body.replaceChildren(photosTab.el);
	photosTab.render();

	const lifelineScroller = photosTab.el.querySelector("[data-lifeline-scroll]");
	assert.ok(lifelineScroller, "face-per-year strip scroller exists");
	assert.equal(lifelineScroller.classList.contains("hscroll-track"), true, "face-per-year strip wired with enhanceHorizontalScroll");
	assert.equal(lifelineScroller.parentElement.style.getPropertyValue("--hscroll-surface"), "var(--bg)");
	assert.equal(photosTab.el.querySelectorAll(".pp-wp").length, 12, "all 12 years remain accessible via horizontal pan");

	const oftenTrack = photosTab.el.querySelector("[data-often-track]");
	assert.ok(oftenTrack, "Often with strip scroller exists");
	assert.equal(oftenTrack.classList.contains("hscroll-track"), true, "Often with strip wired with enhanceHorizontalScroll");
	assert.equal(oftenTrack.parentElement.classList.contains("hscroll-compact"), true, "Often with strip uses compact edge cues");
	assert.equal(oftenTrack.parentElement.style.getPropertyValue("--hscroll-surface"), "var(--bg)");
	assert.ok(oftenTrack.parentElement.querySelector(".hscroll-edge-r"), "Often with strip mounts right pan chevron");

	const placesTrack = photosTab.el.querySelector("[data-places-track]");
	assert.ok(placesTrack, "Places strip scroller exists");
	assert.equal(placesTrack.classList.contains("hscroll-track"), true, "Places strip wired with enhanceHorizontalScroll");
	assert.equal(placesTrack.parentElement.classList.contains("hscroll-compact"), true, "Places strip uses compact edge cues");
	assert.equal(placesTrack.parentElement.style.getPropertyValue("--hscroll-surface"), "var(--bg)");
	assert.ok(placesTrack.parentElement.querySelector(".hscroll-edge-r"), "Places strip mounts right pan chevron");
	photosTab.destroy();

	// B) Social Circles / Untangle / Seasons panning strips.
	const { createWithPage } = await import("../../apps/web/src/people/with-page.mjs");
	const host = document.createElement("div");
	body.replaceChildren(host);
	const withData = {
		me: "person:me",
		nodes: [
			{ key: "person:me", personId: "me", moments: 40, years: { 2020: 20, 2024: 20 } },
			{ key: "person:a", personId: "a", moments: 15, years: { 2020: 5, 2024: 10 } },
			{ key: "person:b", personId: "b", moments: 12, years: { 2020: 4, 2024: 8 } },
		],
		edges: [{ a: "person:a", b: "person:b", weight: 10 }],
		circles: [{ index: 0, keys: ["person:a", "person:b"], moments: 10, firstYear: 2020, lastYear: 2024, years: { 2020: 4, 2024: 6 }, strength: "clear", share: 0.8, offers: [] }],
		maybeCollages: { total: 0, photos: [] },
		bridges: [],
	};
	const withPage = createWithPage(host, {
		people: { circles: async () => withData },
		index: {
			ready: async () => {},
			get: (id) => ({ me: { id: "me", name: "Me", circles: [] }, a: { id: "a", name: "Anna", circles: ["Friends"] }, b: { id: "b", name: "Bo", circles: ["Friends"] } })[id],
			all: () => [{ id: "me", name: "Me", circles: [] }, { id: "a", name: "Anna", circles: ["Friends"] }, { id: "b", name: "Bo", circles: ["Friends"] }],
		},
		pictures: { avatar: () => '<span class="pp-av">A</span>', faceImage: (id) => `<img src="/crop/${id}">` },
		context: {
			prefs: { get: () => null, set() {}, flush() {} },
			engine: { items: { thumbnailUrl: (id) => `/thumb/${id}` } },
			openPhoto() {},
		},
		say() {},
		go() {},
	}, { initialMode: "untangle" });
	await withPage.load();
	await settle();

	assert.equal(host.querySelector(".pw-head .seg").classList.contains("hscroll-track"), true, "Social Circles mode strip wired with enhanceHorizontalScroll");
	assert.equal(host.querySelector(".pw-list").classList.contains("hscroll-track"), true, "Untangle task strip wired with enhanceHorizontalScroll");

	await withPage.setMode("seasons");
	await settle();
	assert.equal(host.querySelector(".pw-sbar .seg").classList.contains("hscroll-track"), true, "Seasons filter strip wired with enhanceHorizontalScroll");
	assert.equal(host.querySelector(".pw-lanes-scroll").classList.contains("hscroll-track"), true, "Seasons lanes strip wired with enhanceHorizontalScroll");
	withPage.destroy();

	// C) CSS single-row mobile & scrollbar hiding contract.
	const css = readFileSync(new URL("../../apps/web/src/people/people.css", import.meta.url), "utf8");
	assert.match(css, /\.pp-way-scroll\s*\{[^}]*scrollbar-width:\s*none/);
	assert.match(css, /\.pp-secnav\s*\{[^}]*scrollbar-width:\s*none/);
	assert.match(css, /\.pw-lanes-scroll\s*\{[^}]*scrollbar-width:\s*none/);
	assert.match(css, /body\.mobile \.pp-photos \.pp-often-strip,\s*body\.mobile \.pp-photos \.pp-places-strip\s*\{[^}]*flex-wrap:\s*nowrap;[^}]*overflow-x:\s*auto;[^}]*scrollbar-width:\s*none/);
	assert.match(css, /body\.mobile \.pp-photos \.pp-often-strip > \.pp-with\.big \.pp-av\s*\{\s*--pp-size:\s*1\.75rem !important;\s*\}/);
});
