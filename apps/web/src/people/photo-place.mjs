// "What is this place?" from one photo: the sheet the People page opens for a place the photos keep coming back to,
// opened at the photo's own position, with the people in the photo offered first for whose place it is.
import { createPeople } from "../engine/people.mjs";
import { createPictures } from "./faces.mjs";
import { createIndex } from "./index.mjs";
import { openPlaceSheet } from "./place-sheet.mjs";

/**
 * @param {object} context  see shell/areas.mjs
 * @param {object} what
 * @param {number} what.lat
 * @param {number} what.lon
 * @param {string} what.name         the address or place name the photo shows, as the sheet's first name
 * @param {string[]} what.personIds  the people named in the photo
 * @param {string} [what.picture]    the photo's thumbnail
 * @param {() => void} [what.saved]
 */
export async function openPhotoPlace(context, { lat, lon, name = "", address = "", featureName = "", local = "", town = "", country = "", placeName = "", placeHow = "", personIds = [], picture, saved }) {
	const people = createPeople(context.engine.client);
	const index = createIndex(people);
	index.load();
	await index.ready();
	const env = { people, index, pictures: createPictures(people, context.engine.items), context, say: (message, undo, options) => context.status(message, undo, options), go: (path) => context.go(path), refresh: () => {} };
	const place = {
		key: "photo",
		latitude: lat,
		longitude: lon,
		radiusM: 60,
		hint: personIds.length ? "home" : null,
		name,
		address,
		featureName,
		local,
		town,
		country,
		placeName,
		placeHow,
		people: personIds.map((personId) => ({ personId })),
		fromPhoto: true,
	};
	openPlaceSheet({ env, place, pictures: picture ? [picture] : [], saved: () => saved?.() });
}
