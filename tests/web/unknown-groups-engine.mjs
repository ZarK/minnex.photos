// A stand-in for the engine's list of groups "Who is this?" reads: the keys of the list, each group by its id with a
// tag of its card, and the cards of the groups asked for by id. The groups are given in the list's order, those seen
// on two days or more first.

/** A short tag of a value: the same value gives the same tag. */
function tagOf(value) {
	let hash = 5381;
	for (const char of JSON.stringify(value)) hash = ((hash * 33) ^ char.charCodeAt(0)) >>> 0;
	return hash.toString(16);
}

/**
 * What a read of the list's keys answers: the first `limit` groups seen on `minDays` to `maxDays` days (every one
 * without a limit), with the counts of the whole list.
 * @param {{ groupId: string, recurring: boolean }[]} groups
 * @param {{ minDays?: number, maxDays?: number, limit?: number, ifTag?: string | null }} [asked]
 */
export function keysAnswer(groups, { minDays = 2, maxDays = Infinity, limit = Infinity, ifTag = null } = {}) {
	const days = (group) => (group.recurring ? 2 : 1);
	const keys = groups.filter((group) => days(group) >= minDays && days(group) <= maxDays).slice(0, limit).map((group) => ({ groupId: group.groupId, tag: tagOf(group) }));
	const tag = tagOf(keys);
	const counts = { recurring: groups.filter((group) => group.recurring).length, oneDay: groups.filter((group) => !group.recurring).length };
	return ifTag === tag ? { tag, ...counts, same: true } : { tag, ...counts, keys };
}

/**
 * What a read of some cards answers: those of the groups listed, in the order asked, each with its tag.
 * @param {{ groupId: string }[]} groups
 * @param {string[]} groupIds
 */
export function cardsAnswer(groups, groupIds) {
	const byId = new Map(groups.map((group) => [group.groupId, group]));
	return { groups: groupIds.filter((id) => byId.has(id)).map((id) => ({ ...byId.get(id), tag: tagOf(byId.get(id)) })) };
}
