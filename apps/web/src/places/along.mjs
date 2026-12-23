// The people who were along, on a trip's or a workout's page: a portrait, a name and, where it is known, in how
// many photos. Every value that comes from the engine goes through esc().
import { faceCropUrl } from "../engine/places.mjs";
import { esc, fmt } from "../ui/format.mjs";

const initials = (name) => (name ?? "").split(/\s+/).filter(Boolean).slice(0, 2).map((part) => part[0]).join("").toUpperCase();

/**
 * @param {Array<{ id: string, name: string, shortName?: string, portrait?: { faceId?: string } | null, count?: number }>} people
 */
export function alongHtml(people) {
	return people.map((person) => {
		const face = person.portrait?.faceId ? `<img src="${esc(faceCropUrl(person.portrait.faceId, 72))}" alt="">` : esc(initials(person.name));
		const count = person.count ? `<small>in ${fmt(person.count)} ${person.count === 1 ? "photo" : "photos"}</small>` : "";
		return `<button type="button" class="pl-person" data-act="person" data-id="${esc(person.id)}"><span class="pl-face">${face}</span><span class="pl-pn">${esc(person.shortName || person.name)}${count}</span></button>`;
	}).join("");
}

/**
 * The people of some photos, named ones only, most photographed first: those who are hidden and the person
 * this library is about are left out. Their names and portraits come in one request.
 * @param {{ many: (ids: string[]) => Promise<Array<object | null>> }} cards  the engine's person cards
 * @param {Array<{ id: string, count: number }>} counted  people with the number of photos they are in
 * @param {number} limit
 */
export async function namedAlong(cards, counted, limit) {
	const asked = counted.slice(0, limit * 2);
	const found = await cards.many(asked.map((entry) => entry.id)).catch(() => []);
	return found.map((person, at) => (person ? { ...person, count: asked[at].count } : null))
		.filter((person) => person && !person.hidden && !person.isMe && person.name).slice(0, limit);
}
