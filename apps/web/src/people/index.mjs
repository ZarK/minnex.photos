// Everyone the library has named, and the pets, kept in the page so a name can be found while typing. The engine lists
// people in pages as large as it gives; the index reads them one after another and can be asked at any moment for
// what it has. Every answer also carries the page's naming counts, circle chips and groups, kept beside the names.
// Each entry keeps its `kind` ("person" or "animal"), and a pet its `species`: a search for an animal face finds pets
// of every species and of none, those of the face's species first, a search for a person's face only people.
import { relName } from "./model.mjs";

/** The largest page the engine lists: one read for up to this many people. */
const PAGE = 2000;
let made = 0;

/**
 * Every entry of one kind, page after page; the first page as the engine answered it.
 * @param {ReturnType<typeof import("../engine/people.mjs").createPeople>} people
 * @param {"person" | "animal"} kind
 * @param {string} surface  the surface the reads are made on
 * @returns {Promise<{ found: object[], first: object | null }>}
 */
export async function readKind(people, kind, surface) {
	const found = [];
	let first = null;
	for (let offset = 0; ; offset += PAGE) {
		const page = await people.list({ offset, limit: PAGE, ...(kind === "animal" ? { kind } : {}) }, surface);
		first ??= page;
		found.push(...(page.people ?? []).map((entry) => ({ ...entry, kind: entry.kind ?? kind })));
		if (found.length >= (page.page?.total ?? 0) || (page.people ?? []).length === 0) break;
	}
	return { found, first };
}

/**
 * @param {ReturnType<typeof import("../engine/people.mjs").createPeople>} people
 */
export function createIndex(people) {
	let list = [];
	let pets = [];
	let byId = new Map();
	let meta = null;
	let loading = null;
	let stale = false;
	/** Told after a read, once no newer read is waiting: what the names show is then the latest. */
	const listeners = new Set();
	// Each index reads on its own surface, so two of them never cancel each other's reads.
	const surface = `people-index-${++made}`;

	async function read() {
		const [persons, animals] = await Promise.all([readKind(people, "person", `${surface}-person`), readKind(people, "animal", `${surface}-animal`)]);
		list = persons.found;
		pets = animals.found;
		byId = new Map([...pets, ...list].map((person) => [person.id, person]));
		const { first } = persons;
		meta = first ? { naming: first.naming, chips: first.chips, groups: first.groups } : null;
		return true;
	}

	/** The entries of a kind: the people, or the pets. */
	const ofKind = (kind) => (kind === "animal" ? pets : list);

	function load() {
		if (!loading) {
			loading = read().catch((error) => {
				if (error?.name !== "AbortError") console.error(error);
				return false;
			}).then((done) => {
				loading = null;
				if (stale) {
					stale = false;
					load();
				} else if (done) {
					for (const listener of listeners) {
						try {
							listener();
						} catch (error) {
							console.error(error);
						}
					}
				}
			});
		} else {
			stale = true;
		}
		return loading;
	}

	const words = (person) => [person.name, ...(person.alsoCalled ?? [])].filter(Boolean).map((text) => text.toLowerCase());

	return Object.freeze({
		/** Reads everyone again; what was read before stays usable meanwhile. */
		load,
		/** Waits until the first read has populated the names (returns immediately once loaded). */
		async ready() {
			if (meta !== null || !loading) return;
			await loading;
		},
		/** Calls `listener` after each read that is the latest asked for; returns what stops it. */
		onLoaded(listener) {
			listeners.add(listener);
			return () => listeners.delete(listener);
		},
		/** The naming counts, circle chips and groups of the last read, or null before the first. */
		meta: () => meta,
		/** A person or a pet by id. */
		get: (id) => byId.get(id),
		/** Everyone the library has named: the people, not the pets. */
		all: () => list,
		searchContacts: (text, options) => people.searchContacts(text, options),
		/**
		 * Whether someone of `kind` already has exactly this name (other names do not count), among those not in
		 * `exclude`.
		 */
		hasName: (text, exclude = new Set(), kind = "person") => ofKind(kind).some((person) => !exclude.has(person.id) && person.name.trim().toLowerCase() === text.trim().toLowerCase()),
		/** The first names by id, for "Anna’s sister": of the people and pets, or of one kind. */
		firstNames: (kind) => new Map((kind ? ofKind(kind) : [...list, ...pets]).map((person) => [person.id, person.shortName || person.name])),
		/**
		 * People whose name or other name has the words in it: an exact name first, then names that start with them,
		 * then (for pets) those of `species` when it is given, then the most photographed. `kind` "animal" searches the
		 * pets instead, of every species and of none. The people you hid are offered only with `hiddenExact`, and then
		 * only for their exact name, which always comes first, so the limit never cuts it.
		 */
		search(text, { exclude = new Set(), limit = 6, kind = "person", species = null, hiddenExact = false } = {}) {
			const needle = text.trim().toLowerCase();
			if (!needle) return [];
			const exact = (person) => person.name.trim().toLowerCase() === needle;
			const starts = (person) => words(person).some((word) => word.startsWith(needle));
			const ofSpecies = (person) => Boolean(species) && person.species === species;
			return ofKind(kind)
				.filter((person) => !exclude.has(person.id) && (person.hidden ? hiddenExact && exact(person) : words(person).some((word) => word.includes(needle))))
				.sort((a, b) => Number(exact(b)) - Number(exact(a)) || Number(starts(b)) - Number(starts(a)) || Number(ofSpecies(b)) - Number(ofSpecies(a)) || (b.photoCount ?? 0) - (a.photoCount ?? 0))
				.slice(0, limit);
		},
		/** What a person is to you, in words: "Your sister", or nothing. */
		relationText(person) {
			return person?.relationToMe?.kind ? `Your ${relName(person.relationToMe.kind, person.sex).toLowerCase()}` : "";
		},
	});
}
