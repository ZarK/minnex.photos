// The faces of one photo, as the sheet "Who is in this photo?" and the face viewer need them: boxes turned the way
// the photo is shown, which face is asked about next, and where a face sits among those left. No DOM here.

/** A box as [centre x, centre y, width, height] in fractions of the picture, turned clockwise by quarter turns. */
export function turnBox(box, quarterTurns = 0) {
	let [x, y, w, h] = box;
	for (let turn = 0; turn < (((quarterTurns % 4) + 4) % 4); turn += 1) [x, y, w, h] = [1 - y, x, h, w];
	return [x, y, w, h];
}

/** The rectangle of a box as fractions: { left, top, width, height }. */
export const boxRect = ([x, y, w, h]) => ({ left: x - w / 2, top: y - h / 2, width: w, height: h });

/** A box as CSS percentages of the picture it sits over. */
export function boxStyle(box) {
	const rect = boxRect(box);
	return `left:${(rect.left * 100).toFixed(3)}%;top:${(rect.top * 100).toFixed(3)}%;width:${(rect.width * 100).toFixed(3)}%;height:${(rect.height * 100).toFixed(3)}%`;
}

/** Line width limits (in CSS px) for a face box from its shorter on-screen side. */
export const BOX_LINE = { min: 1.5, max: 4, per: 80 };

/**
 * Line width in CSS px for a face box from its shorter on-screen side.
 * A highlighted box is always twice as wide as a normal box of the same size.
 * @param {number} shortSide  shorter side of the box on screen, in CSS px
 * @param {boolean} [current]  whether this face is highlighted
 */
export function boxLine(shortSide, current = false) {
	const span = Number.isFinite(shortSide) && shortSide > 0 ? shortSide : 0;
	const normal = Math.min(BOX_LINE.max, Math.max(BOX_LINE.min, span / BOX_LINE.per));
	return current ? normal * 2 : normal;
}

/**
 * The faces the sheet asks about, from the engine's answer for one photo: the unnamed faces, each with its number,
 * left to right as the photo is shown. A face keeps its number while the sheet is open, also after others are named.
 * @param {{ faces?: Array<{ faceId: string, number: number }>, unnamed?: string[] }} answer
 * @returns {string[]} face ids in number order
 */
export function askedFaces(answer) {
	const number = new Map((answer.faces ?? []).map((face) => [face.faceId, face.number]));
	return [...(answer.unnamed ?? [])].sort((a, b) => (number.get(a) ?? 0) - (number.get(b) ?? 0));
}

/** The already-named faces of one photo, in left-to-right number order. */
export function namedFaces(answer) {
	return (answer.faces ?? [])
		.filter((face) => Boolean(face.owner))
		.sort((a, b) => (a.number ?? 0) - (b.number ?? 0))
		.map((face) => face.faceId);
}

/** Every face in one photo that can be named or edited: unnamed asked faces plus named faces, in number order. */
export function editableFaces(answer) {
	const asked = new Set(answer.unnamed ?? []);
	return (answer.faces ?? [])
		.filter((face) => Boolean(face.owner) || asked.has(face.faceId))
		.sort((a, b) => (a.number ?? 0) - (b.number ?? 0))
		.map((face) => face.faceId);
}

/**
 * Chooses which face opens selected first in the photo face editor:
 * 1. If `highlightPersonId` is supplied, the first face owned by that person.
 * 2. Else the first unnamed face when any exist.
 * 3. Else when editing named faces, the first face of any person appearing on two or more faces (duplicate-person card),
 *    falling back to the leftmost named face.
 */
export function initialPhotoFace(answer, { highlightPersonId = null } = {}) {
	const faces = [...(answer.faces ?? [])].sort((a, b) => (a.number ?? 0) - (b.number ?? 0));
	if (highlightPersonId) {
		const highlighted = faces.find((face) => face.owner?.personId === highlightPersonId);
		if (highlighted) return highlighted.faceId;
	}
	const unnamed = askedFaces(answer);
	if (unnamed.length > 0) return unnamed[0];
	const counts = new Map();
	for (const face of faces) {
		const pid = face.owner?.personId;
		if (pid) counts.set(pid, (counts.get(pid) ?? 0) + 1);
	}
	const dup = faces.find((face) => face.owner?.personId && (counts.get(face.owner.personId) ?? 0) >= 2);
	if (dup) return dup.faceId;
	return namedFaces(answer)[0] ?? null;
}

/** The face to ask about after `answered` left the list: the leftmost one still without a name. */
export const afterAnswer = (remaining) => remaining[0] ?? null;

/** The face of the answer that stands for `id`, which may be one of the copies folded into another face. */
export const faceIn = (answer, id) => answer?.faces?.find((face) => face.faceId === (answer.alias?.[id] ?? id)) ?? null;

/** The face after `current` in number order, wrapping to the first; null when there is no other face. */
export function skipTo(remaining, current) {
	if (remaining.length < 2) return null;
	return remaining[(remaining.indexOf(current) + 1) % remaining.length];
}

/** "Face 1 of 3": where `current` stands among the faces still to name. */
export const positionText = (remaining, current) => `Face ${remaining.indexOf(current) + 1} of ${remaining.length}`;

/**
 * The faces of the photo that are not the current one and have no owner: the count for "N other faces not named".
 * @param {Array<{ faceId: string, owner?: unknown }>} faces
 */
export const otherUnnamed = (faces, currentId) => faces.filter((face) => !face.owner && face.faceId !== currentId).length;

/**
 * The people a face's name bar offers: the engine's candidates for this face, first, up to six. The engine already
 * puts the suggested person in front when they are not in the photo.
 */
export const barCandidates = (candidates, limit = 6) => (candidates ?? []).slice(0, limit);

/**
 * What the picture's box for a face looks like: the face being asked about now, another face the sheet asks about,
 * a named face, or none (a face the sheet does not ask about and nobody owns has no box).
 */
export function boxKind(face, { current, asked }) {
	if (face.faceId === current) return "current";
	if (asked.includes(face.faceId)) return "asked";
	return face.owner ? "named" : null;
}

/**
 * The faces picked after a click on `id`: a plain click picks that face alone; with Shift, Ctrl or Cmd it is added to
 * the picked faces, or taken out of them (the last picked face always stays). Picked faces keep number order.
 * @param {string[]} picked  face ids, in number order
 * @param {string} id
 * @param {{ extend?: boolean, order: (ids: string[]) => string[] }} options
 */
export function pickFace(picked, id, { extend = false, order }) {
	if (!extend) return [id];
	if (!picked.includes(id)) return order([...picked, id]);
	return picked.length > 1 ? picked.filter((entry) => entry !== id) : picked;
}

/**
 * The asked faces whose box centre lies in a rectangle drawn over the picture (fractions of the picture, any corner
 * first), boxes turned the way the photo is shown.
 * @param {Array<{ faceId: string, box: number[] }>} faces
 * @param {string[]} asked
 * @param {{ x1: number, y1: number, x2: number, y2: number }} rect
 */
export function facesInRect(faces, asked, rect, quarterTurns = 0) {
	const [left, right] = [Math.min(rect.x1, rect.x2), Math.max(rect.x1, rect.x2)];
	const [top, bottom] = [Math.min(rect.y1, rect.y2), Math.max(rect.y1, rect.y2)];
	return faces.filter((face) => asked.includes(face.faceId)).filter((face) => {
		const [x, y] = turnBox(face.box, quarterTurns);
		return x >= left && x <= right && y >= top && y <= bottom;
	}).map((face) => face.faceId);
}

/** "Who is face 3?" for one face, "Who are faces 3, 5 and 8?" for a few, "Who are these 9 faces?" for more. */
export function askText(numbers) {
	if (numbers.length === 1) return `Who is face ${numbers[0]}?`;
	if (numbers.length <= 4) return `Who are faces ${numbers.slice(0, -1).join(", ")} and ${numbers.at(-1)}?`;
	return `Who are these ${numbers.length} faces?`;
}

/** Each face of a photo is a different person; only in a collage can one name go on several faces. */
export const canNameTogether = (collage, count) => count === 1 || collage === true;

/** Label above the picker when a named face is selected for review or reassignment. */
export const namedFaceAskText = (number, ownerName) => (ownerName ? `Face ${number} is named ${ownerName}. Reassign or remove:` : `Face ${number} is named. Reassign or remove:`);
