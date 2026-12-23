// The words and the numbers of the faces that are set aside: the page's line about them and what each part of the
// review says. No DOM here.

/** The two kinds of set-aside faces, in the order the review shows them. */
export const ASIDE_KINDS = Object.freeze([
	{ key: "you", answer: "you", title: "You set these aside", label: "Set aside by you" },
	{ key: "lookAlikes", answer: "lookAlike", title: "Set aside because they look like them", label: "Set aside for looking like them" },
]);

const faces = (n) => `${n.toLocaleString("en")} ${n === 1 ? "face" : "faces"}`;

/**
 * How many faces are set aside, from the naming counts of the people page: of every kind, and how many of those you set
 * aside are animals' faces.
 * @param {{ setAsideByUser?: number, setAsideAsLookAlikes?: number, setAsideAnimalsByUser?: number }} naming
 * @returns {{ you: number, lookAlikes: number, animals: number }}
 */
export function asideCounts(naming) {
	return { you: naming?.setAsideByUser ?? 0, lookAlikes: naming?.setAsideAsLookAlikes ?? 0, animals: naming?.setAsideAnimalsByUser ?? 0 };
}

/**
 * The line on the people page: what is set aside, and that nobody is asked about it, people's faces and animals' faces
 * counted apart. Empty when the user set no face aside (faces set aside for looking like a stranger only follow from
 * that).
 * @param {{ you: number, lookAlikes: number, animals?: number }} counts
 */
export function asideLine({ you, lookAlikes, animals = 0 }) {
	if (!you) return "";
	const ofAnimals = Math.min(animals, you);
	const ofPeople = you - ofAnimals;
	const what = [ofPeople ? `${faces(ofPeople)} of people` : "", ofAnimals ? `${faces(ofAnimals)} of animals` : ""].filter(Boolean).join(" and ");
	const verb = you === 1 ? "is" : "are";
	const more = lookAlikes ? `, and ${lookAlikes.toLocaleString("en")} more that look like them` : "";
	return `${what} you don’t know ${verb} set aside${more}. Nobody asks about them.`;
}

/** The learning set of a face as the reads give it: "person", or an animal's species ("cat", "dog"). */
export const faceSet = (face) => (face?.kind === "animal" ? face.species ?? "animal" : "person");

/** What the review's header says under its title. */
export function asideMeta({ you, lookAlikes }) {
	const mine = `${faces(you)} you set aside`;
	return lookAlikes ? `${mine}, and ${faces(lookAlikes)} set aside because they look like them` : mine;
}

/**
 * A tile of the review as the face grid wants it. A face set aside for looking like someone the user set aside says
 * so under itself.
 * @param {{ faceId: string, minnexItemId?: string, twins?: string[], capturedAt?: string | null, setAside?: string }} tile  as the engine gives it
 */
export function asideTile(tile) {
	return {
		faceId: tile.faceId,
		minnexItemId: tile.minnexItemId,
		twins: tile.twins,
		kind: tile.kind ?? "person",
		species: tile.species ?? null,
		...("capturedAt" in tile ? { capturedAt: tile.capturedAt } : {}),
		...(tile.setAside === "lookAlike" ? { caption: "looks like them" } : {}),
		done: null,
	};
}

/**
 * What the footer says an answer is for: the chosen faces, else every face that has no answer yet.
 * @param {{ chosen: number, open: number }} counts
 */
export function targetText({ chosen, open }) {
	if (open === 0) return "Every face here has an answer";
	if (chosen) return chosen === 1 ? "The selected one" : `The ${chosen.toLocaleString("en")} selected`;
	if (open === 1) return "This one";
	return `All ${open.toLocaleString("en")}`;
}
