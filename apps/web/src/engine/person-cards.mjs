// The few facts a page needs to name a person (name, short name, portrait), for any number of persons in one
// request. Pages that only name people (a photo's faces, the people of a trip or a day) ask for their cards
// instead of reading each person whole. Asks made within a moment are sent together, and an answer is kept
// until people change.
//
// Engine contract: POST /api/app/people/cards { personIds: string[] } →
//   { people: [{ id, name, shortName, hidden, isMe, portrait: { faceId } | null }] }; unknown ids are left out.

const MOST = 200;

/**
 * @param {{ post: (path: string, body: unknown) => Promise<any> }} client
 * @param {{ waitMs?: number }} [options]
 */
export function createPersonCards(client, { waitMs = 10 } = {}) {
	/** @type {Map<string, Promise<object | null>>} */
	const known = new Map();
	/** @type {Map<string, { resolve: (card: object | null) => void, reject: (error: unknown) => void }>} */
	let waiting = new Map();
	let timer = 0;

	function send() {
		const batch = waiting;
		waiting = new Map();
		timer = 0;
		const ids = [...batch.keys()];
		for (let at = 0; at < ids.length; at += MOST) {
			const part = ids.slice(at, at + MOST);
			client.post("/people/cards", { personIds: part }).then((answer) => {
				// A person merged into another is answered with the card of the one it went into.
				const byId = new Map();
				for (const card of answer?.people ?? []) {
					byId.set(card.id, card);
					if (card.resolvedFrom) byId.set(card.resolvedFrom, card);
				}
				for (const id of part) batch.get(id).resolve(byId.get(id) ?? null);
			}, (error) => {
				for (const id of part) {
					known.delete(id);
					batch.get(id).reject(error);
				}
			});
		}
	}

	/** One person's card, or null for a person the engine does not know. */
	function get(personId) {
		if (!personId) return Promise.resolve(null);
		let card = known.get(personId);
		if (!card) {
			card = new Promise((resolve, reject) => waiting.set(personId, { resolve, reject }));
			known.set(personId, card);
			if (!timer) timer = setTimeout(send, waitMs);
		}
		return card;
	}

	return Object.freeze({
		get,
		/** The cards of many persons, in the order asked; null for unknown ones. */
		many: (personIds) => Promise.all(personIds.map(get)),
		/** Names or portraits may have changed: ask again next time. */
		forget: () => known.clear(),
	});
}
