// People (engine contract 3.3 and 4.3.10–4.3.13): who is in the library, the faces that are not named yet, a
// person with everything known about them, the family, circles and places people go, and the commands that
// change them. Every command records where the decision was made (its surface).
import { appUrl } from "./base-path.mjs";
import { query } from "./client.mjs";

const PEOPLE = "people_page";
const PERSON = "person_page";
const FACES = "face_review";
/** The surface of the sheet that names the faces of one photo. */
export const PHOTO_FACES = "photo_faces";
const PLACES = "what_is_this_place";

/** How much two face boxes of one photo must overlap (intersection over union) to be the same face found twice. */
const SAME_FACE_OVERLAP = 0.5;

function overlap([ax, ay, aw, ah], [bx, by, bw, bh]) {
	const across = Math.min(ax + aw / 2, bx + bw / 2) - Math.max(ax - aw / 2, bx - bw / 2);
	const down = Math.min(ay + ah / 2, by + bh / 2) - Math.max(ay - ah / 2, by - bh / 2);
	if (across <= 0 || down <= 0) return 0;
	const shared = across * down;
	return shared / (aw * ah + bw * bh - shared);
}

/**
 * The faces of one photo with each face once. The engine lists a face for every file copy of the photo that was
 * read, so the same face can come back two or three times with almost the same box. Boxes that overlap are one face:
 * it keeps the first one's id, gains `copies` (every id it stands for), takes an owner and a suggestion from any of
 * them, and is numbered from the left. `alias` maps each id that was folded in to the id that stands for it, and
 * `unnamed` lists the faces without an owner.
 * @param {{ faces?: object[], unnamed?: string[] }} answer  the engine's faces of a photo
 * @returns {object} the answer with `faces` (one per face), `unnamed`, `alias`
 */
export function oneFacePerPlace(answer) {
	if (!answer || !Array.isArray(answer.faces)) return answer;
	const groups = [];
	for (const face of [...answer.faces].sort((a, b) => (a.number ?? 0) - (b.number ?? 0))) {
		const group = face.box ? groups.find((entry) => entry.face.box && overlap(entry.face.box, face.box) >= SAME_FACE_OVERLAP) : null;
		if (group) group.copies.push(face);
		else groups.push({ face, copies: [face] });
	}
	const alias = {};
	const faces = groups.map(({ face, copies }) => {
		for (const copy of copies) alias[copy.faceId] = face.faceId;
		const named = copies.find((copy) => copy.owner);
		const suggested = copies.find((copy) => copy.suggestion);
		return { ...face, owner: named?.owner ?? null, suggestion: face.suggestion ?? suggested?.suggestion ?? null, copies: copies.map((copy) => copy.faceId) };
	});
	faces.sort((a, b) => (a.box?.[0] ?? 0) - (b.box?.[0] ?? 0));
	faces.forEach((face, at) => { face.number = at + 1; });
	const asked = new Set((answer.unnamed ?? []).map((id) => alias[id] ?? id));
	return { ...answer, faces, alias, unnamed: faces.filter((face) => !face.owner && asked.has(face.faceId)).map((face) => face.faceId) };
}

/** The most tiles one page of a people read holds: the engine's largest page. */
export const PAGE_MOST = 2_000;

/**
 * Every tile of a read that comes in pages, in the engine's order and each face once: pages of `size` from where the
 * last one ended, until the read's total is reached or a page brings nothing new.
 * @template {{ faceId: string }} T
 * @param {(offset: number, limit: number) => Promise<{ tiles: T[], total: number }>} read  one page
 * @param {{ first?: { tiles: T[], total: number } | null, size?: number }} [options]  first: the first page, when it
 *   was read already
 * @returns {Promise<{ tiles: T[], total: number }>}
 */
export async function readAll(read, { first = null, size = PAGE_MOST } = {}) {
	const tiles = [];
	const seen = new Set();
	let page = first ?? await read(0, size);
	let offset = 0;
	for (;;) {
		offset += page.tiles.length;
		let added = 0;
		for (const tile of page.tiles) {
			if (seen.has(tile.faceId)) continue;
			seen.add(tile.faceId);
			tiles.push(tile);
			added += 1;
		}
		if (offset >= page.total || added === 0) return { tiles, total: page.total };
		page = await read(offset, size);
	}
}

/** A name for the commands of one action, so one Undo takes them all back. */
const groupId = () => `people-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;

export function createPeople(client) {
	const write = (command, { targets, payload = {}, surface, group }) =>
		client.post(`/intent/${command}`, { targets, payload, surface, ...(group ? { group } : {}) });
	const personPath = (personId) => `/people/${encodeURIComponent(personId)}`;

	return Object.freeze({
		// ---------- Reading ----------
		/**
		 * The people page's persons in pages, with the naming counts and the circle chips.
		 * Without a group: everyone the page knows. `everyone`: those in photos you can see (what the chips count);
		 * `noPhotos`: those in none; `hidden`: the people you hid. The answer's `groups` counts the last two. `kind`
		 * "animal" lists the pets instead, each in the person shape with its `species`, `speciesLabel` and `owners`.
		 * @param {{ circle?: string, favourites?: boolean, noCircle?: boolean, offset?: number, limit?: number, group?: "everyone" | "noPhotos" | "hidden", kind?: "person" | "animal" }} [options]
		 */
		list: ({ circle, favourites, noCircle, offset = 0, limit = 60, group, kind } = {}, surface = "people-list") =>
			client.get(`/people${query({ circle, favourites: favourites ? "true" : undefined, noCircle: noCircle ? "true" : undefined, offset, limit, group, kind: kind === "animal" ? kind : undefined })}`, { surface }),
		/**
		 * The first `limit` unknown groups (every one without a limit) seen on `minDays` to `maxDays` days, most days
		 * first, each by id with the tag of its card (with its first `faces` faces): { tag, recurring, oneDay, keys:
		 * [{ groupId, tag }] }, the counts those of the whole list. A group "Is this…?" offers as someone named is asked
		 * about there, and is not among them. With `ifTag` the tag of those groups as it still is, the answer is
		 * { tag, recurring, oneDay, same: true }. `kind` "animal" lists the groups of animals' faces, else of people's.
		 */
		unknownGroupKeys: ({ minDays = 2, maxDays, limit, faces = 4, ifTag, kind } = {}, surface = "people-groups") =>
			client.get(`/people/unknown-groups${query({ minDays, maxDays, limit, faces, keys: "true", ifTag, kind: kind === "animal" ? kind : undefined })}`, { surface }),
		/** The cards of these groups, each with its tag; a group that is not listed now is left out: { groups }. */
		unknownGroupCards: (groupIds, { faces = 4 } = {}) => client.post("/people/unknown-groups/cards", { groupIds, faces }),
		/**
		 * One unknown group: a page of its faces in review order (`page.total` counts them all), its counts, and who it
		 * could be.
		 */
		unknownGroup: (groupId, { offset, limit } = {}) => client.get(`/people/unknown-groups/${encodeURIComponent(groupId)}${query({ offset, limit })}`),
		/** Who a set of faces could be: up to five people with their reasons. */
		candidates: (faceIds, { aboutPersonId, excludedPersonIds, photoFace } = {}) =>
			client.post("/people/candidates", { faceIds, ...(aboutPersonId ? { aboutPersonId } : {}), ...(excludedPersonIds?.length ? { excludedPersonIds } : {}), ...(photoFace ? { photoFace: true } : {}) }),
		/** How alike each of the `among` faces is to the selected ones. */
		likeness: (faceIds, among) => client.post("/people/likeness", { faceIds, among }),
		/**
		 * One person with everything known about them. Reads of the same person by different parts of a page do not cancel
		 * one another; `surface` (the person's own page) makes a newer read replace an older one.
		 */
		person: (personId, surface) => client.get(personPath(personId), surface ? { surface } : undefined),
		/** Every physical place (home, cabin, school, etc.) the library knows, with its visible resident stays: { homes }. */
		homes: () => client.get("/homes"),
		/** Every workplace the library knows, with its sites and the people who worked there: { workplaces }. */
		workplaces: () => client.get("/workplaces"),
		/** The faces of one photo, each once and numbered from the left as the photo is shown, with who each is (see `oneFacePerPlace`). */
		facesOfItem: async (minnexItemId, surface) => oneFacePerPlace(await client.get(`/minnex-items/${encodeURIComponent(minnexItemId)}/faces`, surface ? { surface } : undefined)),
		/** A person's faces as tiles in bands: look, maybe, auto, sure. */
		faces: (personId, { band, offset = 0, limit = 120 } = {}) => client.get(`${personPath(personId)}/faces${query({ band, offset, limit })}`, { surface: `person-faces:${band ?? "all"}` }),
		/** Faces that may be the person, strongest first; supports optional { offset, limit } pagination. */
		suggestions: (personId, surfaceOrOptions = "person-suggestions") => {
			const opts = typeof surfaceOrOptions === "string"
				? { surface: surfaceOrOptions }
				: (surfaceOrOptions ?? {});
			const q = query({
				offset: typeof opts.offset === "number" && opts.offset > 0 ? opts.offset : undefined,
				limit: typeof opts.limit === "number" && opts.limit > 0 ? opts.limit : undefined,
			});
			return client.get(`${personPath(personId)}/suggestions${q}`, { surface: opts.surface ?? "person-suggestions" });
		},
		/** Highest-utility viewport-sized review batch across named people/pets and recurring unnamed clusters, or scoped to one personId or groupId. */
		nextReviewBatch: ({ maxFaces = 24, personId, groupId, skippedKeys } = {}) =>
			client.post("/people/review-batch", {
				maxFaces,
				...(personId ? { personId } : {}),
				...(groupId ? { groupId } : {}),
				...(skippedKeys?.length ? { skippedKeys } : {}),
			}),
		/** Whether the engine has read the faces and worked out how alike they are. */
		status: () => client.get("/people/status", { surface: "people-status" }),
		familySuggestions: () => client.get("/people/family-suggestions", { surface: "family-suggestions" }),
		householdSuggestions: () => client.get("/people/household-suggestions", { surface: "household-suggestions" }),
		familyTree: (personId) => client.get(`/people/family-tree${query({ personId })}`, { surface: "family-tree" }),
		/** Who is in photos together: nodes, edges and the circles found; mode is circles, years or around. */
		circles: (mode = "circles", { cameraOnly = false } = {}) => client.get(`/people/circles${query({ mode, cameraOnly: cameraOnly ? "true" : undefined })}`, { surface: "circles" }),
		placesGo: ({ covered = false, limit = 8 } = {}) => client.get(`/places/people-go${query({ covered: covered ? "true" : undefined, limit })}`, { surface: "places-go" }),

		// ---------- Pictures ----------
		/** A square crop around a face. `personId` opens the face on that person's own surfaces even when they are hidden. */
		cropUrl: (faceId, size = 160, personId) => appUrl(`/api/app/faces/${encodeURIComponent(faceId)}/crop${query({ size, personId })}`),

		// ---------- Changes ----------
		newGroup: groupId,
		/**
		 * Adds a person, who may have no photos yet. Answers { created: { personId } }. `contactRef` is the person's
		 * record in another app, { app, kind, id }, when the name was chosen from Contacts: the person is linked to it.
		 */
		create: (name, group, surface = PEOPLE, contactRef = undefined) => write("people.create", { payload: contactRef ? { name, contactRef } : { name }, surface, group }),
		/** Names in Minnex Contacts for what was typed: { configured, contacts: [{ contactRef: { app, kind, id }, name }] }. */
		searchContacts: (name, { signal } = {}) => client.post("/people/contacts/search", { query: name }, { signal }),
		/**
		 * Birthdays from contacts for people who have none: { configured, suggestions: [{ personId, name, contactName,
		 * birthday, born }], pending, sharedNames }. `birthday` is the contact's ("YYYY-MM-DD", or "--MM-DD" without a
		 * year); `born` is the birth value to save, null when the year must be typed. `pending` counts the lookups not
		 * done yet: asked again, the answer has them. `sharedNames` are contacts whose birthday is not offered because
		 * two people here have their name.
		 */
		contactBirthdays: () => client.get("/people/contacts/birthdays", { surface: "contact-birthdays" }),
		/**
		 * What one person's contact card can add: { configured, contactName, offers: [{ type, value, text, born, kind,
		 * searches, title }], linked: [{ contactRef, name }], sharedName }. type is birthday, alias, address or workplace;
		 * contactName is null when no one card is theirs. linked names the contacts the person is linked to; sharedName
		 * is the name of a card not offered because another person here has that name too.
		 */
		contactCard: (personId, surface = "contact-card") => client.get(`${personPath(personId)}/contact-card`, { surface }),
		/** Says no to one thing a contact card offers for a person (type and value as the offer gives them); it is not offered again. */
		rejectContactOffer: (personId, type, value, surface = PERSON, group) => write("people.rejectContactOffer", { targets: [personId], payload: { type, value }, surface, group }),
		/**
		 * Changes a person. Fields: name, alsoCalled, born, died, sex ("f" | "m" | null), circles, favourite,
		 * coverFaceId, contactRef (links the person to a record of another app, { app, kind, id }) and removeContactRef
		 * (takes that link away).
		 */
		update: (personId, changes, surface = PERSON, group) => write("people.update", { targets: [personId], payload: changes, surface, group }),
		setMe: (personId, surface = PERSON) => write("people.setMe", { targets: [personId], surface }),
		clearMe: (surface = PERSON) => write("people.clearMe", { targets: [], surface }),
		merge: (personId, intoPersonId, surface = PERSON) => write("people.merge", { targets: [personId], payload: { intoPersonId }, surface }),
		remove: (personId, surface = PERSON) => write("people.remove", { targets: [personId], surface }),
		setHidden: (personId, hidden, surface = PERSON) => write("setPersonHidden", { targets: [personId], payload: { hidden }, surface }),
		/**
		 * "a is b's kind": a link between two people; `how` names where it came from. A link taken from a family
		 * suggestion gives the links it followed from (`because`), and goes when one of them goes.
		 */
		addLink: (a, b, kind, how = "typed", surface = PERSON, group, because) => write("links.add", { targets: [a, b], payload: { kind, how, ...(because ? { reason: { kind: "family_suggestion", because } } : {}) }, surface, group }),
		removeLink: (a, b, surface = PERSON) => write("links.remove", { targets: [a, b], surface }),
		rejectLink: (a, b, kind, surface = PEOPLE, group) => write("links.rejectSuggestion", { targets: [a, b], payload: { kind }, surface, group }),
		/** Says no to a found circle's offer for one person ("Karla is not in Family"); it is not offered for them again. */
		rejectOffer: (personId, type, value, surface = PEOPLE, group) => write("circles.rejectOffer", { targets: [personId], payload: { type, value }, surface, group }),
		addDate: (personId, date, surface = PERSON) => write("dates.add", { targets: [personId], payload: date, surface }),
		removeDate: (personId, dateId, surface = PERSON) => write("dates.remove", { targets: [personId], payload: { dateId }, surface }),

		/** The faces are the person. Twins (copies and burst frames of the photo) follow unless `twins` is false. */
		assignFaces: (faceIds, personId, { twins = true, group, surface = FACES } = {}) =>
			write("faces.assign", { targets: faceIds, payload: { personId, ...(twins ? {} : { twins: false }) }, surface, group }),
		/** The faces are not the person; `toPersonId` names who they are instead. */
		takeAwayFaces: (faceIds, personId, { toPersonId, twins = true, group, surface = FACES } = {}) =>
			write("faces.takeAway", { targets: faceIds, payload: { personId, ...(toPersonId ? { toPersonId } : {}), ...(twins ? {} : { twins: false }) }, surface, group }),
		markNotFace: (faceIds, surface = FACES, { twins = true, group } = {}) => write("faces.markNotFace", { targets: faceIds, ...(twins ? {} : { payload: { twins: false } }), surface, group }),
		/** A photo is a collage, or not any more: one person can be on many of its faces, and it does not count for who is with whom. */
		setCollage: (minnexItemId, collage, surface = FACES) => write(collage ? "markCollage" : "unmarkCollage", { targets: [minnexItemId], surface }),
		/** Several photos are collages, or not any more, in one answer. */
		setCollages: (minnexItemIds, collage, surface = FACES) => write(collage ? "markCollage" : "unmarkCollage", { targets: minnexItemIds, surface }),
		/** Photos that are not collages: they are not offered as maybe collages again. */
		setNotCollages: (minnexItemIds, surface = FACES) => write("markNotCollage", { targets: minnexItemIds, surface }),
		/** Someone the user does not know: faces like them are set aside too. */
		markStranger: (faceIds, surface = FACES, { twins = true, group } = {}) => write("faces.markStranger", { targets: faceIds, ...(twins ? {} : { payload: { twins: false } }), surface, group }),
		/** Ask about the faces again: they are not set aside for looking like someone the user does not know. */
		markKnown: (faceIds, surface = FACES) => write("faces.markKnown", { targets: faceIds, surface }),
		keepApart: (faceIds, surface = FACES) => write("faces.keepApart", { targets: faceIds, surface }),
		/**
		 * Every one of `faceIds` is kept apart from every one of `fromFaceIds`, and not from each other: one pair at a
		 * time, all in one group so that one Undo takes them all back. Answers how many pairs were kept apart.
		 */
		/** The faces are not the person the other faces are: one command, however many faces on either side. */
		async keepApartFrom(faceIds, fromFaceIds, group, surface = FACES) {
			await write("faces.keepApart", { targets: faceIds, payload: { from: fromFaceIds }, surface, group });
			return faceIds.length;
		},

		addHome: (personId, home, surface = PERSON, group) => write("homes.add", { targets: personId ? [personId] : [], payload: home, surface, group }),
		updateHome: (homeId, changes, surface = PERSON, group) => write("homes.update", { targets: [homeId], payload: changes, surface, group }),
		removeHome: (homeId, surface = PERSON) => write("homes.remove", { targets: [homeId], surface }),
		rejectHomeMember: (homeId, personId, surface = PEOPLE, group) => write("homes.rejectMember", { targets: [homeId, personId], surface, group }),
		addWorkplace: (workplace, surface = PERSON) => write("workplaces.add", { payload: workplace, surface }),
		updateWorkplace: (workplaceId, changes, surface = PERSON, group) => write("workplaces.update", { targets: [workplaceId], payload: changes, surface, group }),
		/** A place people go (a bar, a shop, an area) with a position. */
		addVenue: (venue, surface = PLACES) => write("venues.add", { payload: venue, surface }),
		dismissPlace: (location, radius, surface = PLACES) => write("places.dismissSuggestion", { payload: { location, radius }, surface }),

		/** Whether faces are named for the user when every sign agrees ("on" or "off"). */
		setAutoNaming: (on, surface = PEOPLE) => write("settings.set", { payload: { key: "faces.autoNaming", value: on ? "on" : "off" }, surface }),

		/** Takes back one change set, or every command of a group. */
		undo: (changeSetId, surface = PEOPLE) => client.post("/intent/undo", { payload: { changeSetId }, surface }),
		undoGroup: (group, surface = PEOPLE) => client.post("/intent/undo", { payload: { group }, surface }),

		/**
		 * The first faces of each band of a person's Faces tab in one read. `first` maps a band to how many of its tiles
		 * to give. Answers { bands: counts, lists: { look: { tiles, total }, ... } }.
		 * @param {string} personId
		 * @param {Record<string, number>} first
		 */
		facesByBand: (personId, first) => {
			const bands = Object.keys(first);
			return client.get(`${personPath(personId)}/faces${query({ bands: bands.join(","), first: bands.map((band) => first[band]).join(",") })}`, { surface: "person-faces:bands" });
		},
		/** A person without what is worked out over their photos and faces: name, links, dates, homes and workplaces. */
		personCore: (personId) => client.get(`${personPath(personId)}${query({ parts: "core" })}`),
		/**
		 * More faces of an open "Who is this?" sheet: the first `limit` tiles of those not in `seen`, whatever was answered
		 * meanwhile. `groupId` may be any face of the group. Answers { groupId, following, tiles, page: { total } }.
		 * @param {string} groupId
		 * @param {{ seen: string[], limit?: number }} page
		 */
		unknownGroupFaces: (groupId, { seen, limit }) =>
			client.post(`/people/unknown-groups/${encodeURIComponent(groupId)}/faces`, { seen, ...(limit ? { limit } : {}) }),
		// ---------- What the People page offers ----------
		/**
		 * Persons who may be in the library twice, strongest first: { version, total, pending?, pairs: [{ key, a, b,
		 * keep: { personId, name }, agree, disagree }] }. `pending` while the first pairs are worked out.
		 */
		samePerson: ({ offset = 0, limit = 3, faces = 4 } = {}, surface = "same-person") =>
			client.get(`/people/same-person${query({ offset, limit, faces })}`, { surface }),
		/**
		 * The people and pets with faces that may be them, the most photographed first, with their counts and first faces, a
		 * page from `offset` on: { total, totals: { person, animal }, people: [{ personId, kind, name, portrait, faceCount,
		 * tileCount, itemCount, tiles }] }.
		 * With `personIds`, just those people.
		 */
		suggested: ({ offset, limit = 4, faces = 4, personIds } = {}, surface = "people-suggested") =>
			client.get(`/people/suggested${query({ offset, limit, faces, personIds: personIds?.join(",") })}`, { surface }),
		/** Two records of one person become one: `personId` goes into `intoPersonId`, which keeps the name `name`. */
		mergeKeeping: (personId, intoPersonId, name, surface = PEOPLE) =>
			write("people.merge", { targets: [personId], payload: { intoPersonId, ...(name ? { name } : {}) }, surface }),
		/** The two are not the same person; they are not offered as one again. */
		rejectSame: (a, b, surface = PEOPLE) => write("people.rejectSame", { targets: [a, b], surface }),
	});
}
