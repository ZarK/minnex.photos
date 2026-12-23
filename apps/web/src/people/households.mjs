// Who probably lived at a home: the engine suggests the partner of an adult resident, and the children of
// anyone who lived there for their child years. A suggestion carries its home; one that names it only by
// id has it read from the person it comes through, once.

/**
 * The stay payload to add when accepting a household suggestion: always preserves the engine's
 * computed `from` and `to` (including death-clamped end dates and child spans).
 * @param {{ personId: string, from?: string | null, to?: string | null }} suggestion
 */
export function stayFromSuggestion(suggestion) {
	return {
		personId: suggestion.personId,
		from: suggestion.from ?? null,
		to: suggestion.to ?? null,
	};
}

/**
 * @param {ReturnType<typeof import("../engine/people.mjs").createPeople>} people
 */
export function createHouseholds(people) {
	const homes = new Map();
	const homesOf = (personId) => {
		if (!homes.has(personId)) {
			// A read that fails is not remembered: the next look asks again.
			homes.set(personId, people.personCore(personId).then((person) => person.homes ?? []).catch(() => {
				homes.delete(personId);
				return [];
			}));
		}
		return homes.get(personId);
	};
	return Object.freeze({
		/** The suggestions that have a home the person's page can show, each with its home and its name. */
		async withHomes(suggestions) {
			const found = [];
			for (const entry of suggestions) {
				const home = entry.home ?? (await homesOf(entry.via.personId)).find((candidate) => candidate.id === entry.homeId);
				if (home) found.push({ ...entry, home, label: home.label ?? "" });
			}
			return found;
		},
		/** Forgets what was read, after homes changed. */
		forget: () => homes.clear(),
	});
}
