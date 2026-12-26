// Pure second-level section model for the People page: section definitions, slot visibility mapping,
// URL/query normalization, and live badge counts across People, Pets, Family & circles, and Review. No DOM here.

/** Ordered second-level sections for the People page sticky pill bar. */
export const PEOPLE_SECTIONS = Object.freeze([
	{ key: "all", label: "All" },
	{ key: "people", label: "People" },
	{ key: "pets", label: "Pets", optional: true },
	{ key: "family", label: "Family & circles" },
	{ key: "review", label: "Review", badge: true },
]);

const VALID_KEYS = new Set(PEOPLE_SECTIONS.map((s) => s.key));

/** Which `[data-pp-slot]` panels belong to each second-level section. */
const SECTION_SLOTS = Object.freeze({
	all: new Set(["me", "same", "who", "isthis", "animals", "family", "circles", "aside", "birthdays", "places", "everyone", "pets"]),
	people: new Set(["me", "everyone"]),
	pets: new Set(["pets"]),
	family: new Set(["family", "circles", "birthdays", "places"]),
	review: new Set(["same", "who", "isthis", "animals", "aside"]),
});

/**
 * Normalizes a requested section key (from URL `?section=` or state).
 * @param {string | null | undefined} value
 * @returns {"all" | "people" | "pets" | "family" | "review"}
 */
export function normalizePeopleSection(value) {
	const key = String(value ?? "").trim().toLowerCase();
	return VALID_KEYS.has(key) ? key : "all";
}

/**
 * Returns the Set of visible slot names for `section`.
 * @param {string} section
 * @returns {Set<string>}
 */
export function visibleSlotsForSection(section) {
	return SECTION_SLOTS[normalizePeopleSection(section)] ?? SECTION_SLOTS.all;
}

/**
 * Computes live section counts from naming metadata and individual section readbacks.
 * @param {object} input
 * @param {object | null} [input.naming]
 * @param {number} [input.petsCount]
 * @param {number | null} [input.sameCount]
 * @param {number | null} [input.whoCount]
 * @param {number | null} [input.animalWhoCount]
 * @param {number | null} [input.isThisCount]
 * @param {number | null} [input.familySuggestCount]
 * @returns {{ people: number, pets: number, family: number, review: number }}
 */
export function computePeopleSectionCounts({
	naming = null,
	petsCount = 0,
	sameCount = null,
	whoCount = null,
	animalWhoCount = null,
	isThisCount = null,
	familySuggestCount = null,
} = {}) {
	const num = (v) => (typeof v === "number" && Number.isFinite(v) && v > 0 ? Math.floor(v) : 0);
	const people = num(naming?.people);
	const pets = num(petsCount);
	const family = num(familySuggestCount);
	const same = sameCount !== null ? num(sameCount) : num(naming?.samePerson);
	const who = whoCount !== null ? num(whoCount) : num(naming?.recurringGroups);
	const animals = num(animalWhoCount);
	const isThis = isThisCount !== null ? num(isThisCount) : (num(naming?.facesToConfirm) > 0 ? num(naming?.facesToConfirm) : 0);
	const review = same + who + animals + isThis;
	return { people, pets, family, review };
}

/**
 * Returns the pill descriptors to render in the sticky People section bar.
 * Hides `Pets` when there are no pets unless `activeSection === "pets"`.
 * @param {string} activeSection
 * @param {{ people?: number, pets?: number, family?: number, review?: number }} counts
 */
export function peopleSectionPills(activeSection, counts = {}) {
	const active = normalizePeopleSection(activeSection);
	const pills = [];
	for (const sec of PEOPLE_SECTIONS) {
		const count = sec.key === "all" ? 0 : Math.max(0, Number(counts[sec.key]) || 0);
		if (sec.optional && count === 0 && active !== sec.key) continue;
		pills.push({
			key: sec.key,
			label: sec.label,
			count,
			active: active === sec.key,
			badge: Boolean(sec.badge && count > 0),
		});
	}
	return pills;
}
