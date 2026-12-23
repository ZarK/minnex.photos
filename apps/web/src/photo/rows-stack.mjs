// A stack of photos in the photo view: the words of the film strip's tooltips, why the stack shows the photo it
// shows, and what each face does in this photo. Pure: strings and numbers from the stack part of the detail.
import { levelOf } from "../library/stack-levels.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { firstName, joinDot, link, row } from "./words.mjs";

const tallyOf = (member) => {
	const tally = member.tally ?? {};
	return { n: tally.mainFaces ?? 0, read: tally.readFaces ?? 0, closed: tally.closedEyes ?? 0, smiling: tally.smiling ?? 0, at: tally.atCamera ?? 0, processed: tally.processed === true };
};

/**
 * The frames of the strip to draw: at most `max`, around the shown one, and how many more lie beyond each end.
 * @returns {{ from: number, to: number, before: number, after: number }}
 */
export function stripWindow(count, index, max) {
	if (count <= max) return { from: 0, to: count, before: 0, after: 0 };
	const from = Math.min(Math.max(0, index - Math.floor(max / 2)), count - max);
	return { from, to: from + max, before: from, after: count - from - max };
}

/** The face tally of a frame in words: "Everyone’s eyes open · 2 of 3 smiling · 3 of 3 looking at the camera". */
export function faceTally(member) {
	const t = tallyOf(member);
	if (!t.n || !t.processed) return "";
	if (!t.read) return t.n > 1 ? "Faces turned away" : "Face turned away";
	if (t.n === 1) return joinDot([t.closed ? "Eyes closed" : "Eyes open", t.smiling ? "smiling" : "not smiling", t.at ? "looking at the camera" : "looking away"]);
	return joinDot([t.closed ? `${t.closed} with eyes closed` : "Everyone’s eyes open", `${t.smiling} of ${t.n} smiling`, `${t.at} of ${t.n} looking at the camera`]);
}

/** The tooltip of a frame: "On top" on the cover, then the face tally. */
export const frameTip = (member, isCover) => joinDot([isCover ? "On top" : "", faceTally(member)]);

/** Whether a main face of the frame has closed eyes. */
export const hasClosedEyes = (member) => tallyOf(member).processed && tallyOf(member).closed > 0;

const listText = (items) => (items.length < 2 ? items.join("") : `${items.slice(0, -1).join(", ")} and ${items.at(-1)}`);

/** Why the stack shows the photo it shows, against the other photos in it. */
export function whyCover(stack) {
	if (stack.coverBy === "apple") return "the one picked in Apple Photos";
	if (stack.coverBy !== "faces") return "the sharpest and best-looking of them";
	const all = (stack.members ?? []).map(tallyOf);
	const cover = all[(stack.members ?? []).findIndex((member) => member.minnexItemId === stack.coverMinnexItemId)];
	if (!cover) return "the sharpest and best-looking of them";
	const parts = [];
	if (!cover.closed && all.some((t) => t.closed)) parts.push(cover.n > 1 ? "everyone’s eyes open" : "eyes open");
	const most = (key) => cover[key] > 0 && cover[key] === Math.max(...all.map((t) => t[key])) && all.some((t) => t[key] < cover[key]);
	if (most("smiling")) parts.push(cover.n === 1 ? "a smile" : cover.smiling === cover.n ? "everyone smiling" : "the most smiles");
	if (most("at")) parts.push(cover.n === 1 ? "looking at the camera" : cover.at === cover.n ? "everyone looking at the camera" : "the most faces to the camera");
	return parts.length ? `picked for ${listText(parts)}` : "the faces come out alike in all of them, so the sharpest and best-looking one";
}

const SPOTS = { 2: ["On the left", "On the right"], 3: ["On the left", "In the middle", "On the right"] };

/**
 * What each main face does in this photo, left to right.
 * @param {object} faces  the faces part of the detail
 * @param {string[]} mainIds  the main faces of the photo, from the stack part
 * @param {Map<string, string>} owners  the person id to name, for named faces
 * @returns {{ who: string, what: string, bad: boolean }[]}
 */
export function faceLines(faces, mainIds, owners) {
	if (faces?.readings?.expression !== "read") return [];
	const main = (faces.faces ?? []).filter((face) => mainIds.includes(face.faceId)).sort((a, b) => a.number - b.number);
	return main.map((face, index) => {
		const named = face.owner?.personId ? owners.get(face.owner.personId) : null;
		const who = named ? firstName(named) : SPOTS[main.length]?.[index] ?? (main.length > 1 ? "Someone" : "");
		const read = face.expression?.state === "read";
		const what = read
			? [face.expression.eyesClosed ? "eyes closed" : "eyes open", face.expression.smiling ? "smiling" : "not smiling", face.expression.atCamera ? "looking at the camera" : "looking away"].join(", ")
			: "turned away or hidden";
		return { who, what, bad: !read || face.expression.eyesClosed === true };
	});
}

/**
 * The head of the Stack row: how many photos the stack holds and what kind of stack it is at the slider's step, which
 * photo is on top and the way to change that. `why` adds why the library chose the photo on top.
 * @param {object} stack  the stack part of the detail, at the slider's step (`level`; bursts when it has none)
 * @param {number} count  the members the tile showed
 */
export function stackHead(stack, count, { why = false } = {}) {
	if (why && stack.isCover && !coverByYou(stack)) return `${stackLine(stack, count)}: ${esc(whyCover(stack))}`;
	return joinDot([stackLine(stack, count), changeCover(stack)]);
}

/** "373 photos of one scene": the count, and what kind of stack it is at the slider's step. */
const photosOf = (stack, count) => `${count} photos ${levelOf(stack.level ?? "bursts").kind}`;
const coverByYou = (stack) => stack.userChoice != null && stack.userChoice === stack.coverMinnexItemId;
/** The words of the head of a stack, with its count as it is given: "One of 8 photos taken in the same moment". */
function headWords(stack, count) {
	const photos = photosOf(stack, count);
	if (!stack.isCover) return `One of ${photos}`;
	return coverByYou(stack) ? `On top of ${photos}, chosen by you` : `On top of ${photos}`;
}
/**
 * The way to change which photo is on top: put this one there, or let the library choose again; none on the library's
 * choice. `extra`: more attributes of the link.
 */
const changeCover = (stack, extra = "") => (!stack.isCover ? link("cover", "Set as stack cover", { extra }) : coverByYou(stack) ? link("uncover", "Use automatic cover", { extra }) : "");

/** The Stack section in one line: "On top of 373 photos of one scene", "One of 2 photos taken in the same moment". */
export const stackLine = (stack, count) => headWords(stack, fmt(count));

/**
 * The label of the film strip: the head of the Stack row with its count in bold, its words in a span of their own, so
 * a strip too narrow for them cuts the words and never the way to change the photo on top. Shorter, for a narrower
 * strip, `words` "count" keeps the count alone ("One of 8 · Put this one on top") and "none" the link alone; a label
 * without its full words has them as its tip.
 */
export function filmLabel(stack, count, { words = "full" } = {}) {
	const tip = words === "full" ? "" : ` data-tip="${esc(stackLine(stack, count))}"`;
	const act = changeCover(stack, words === "none" ? tip : "");
	if (words === "none" && act) return act;
	const strong = `<b>${fmt(count)}</b>`;
	const shown = words === "full" ? headWords(stack, strong) : `${stack.isCover ? "On top of" : "One of"} ${strong}`;
	return `<span class="film-w"${tip}>${shown}${act ? " ·" : ""}</span>${act ? ` ${act}` : ""}`;
}

/**
 * The Stack row: the head with why the photo on top is on top, and what each face does in this photo.
 * @param {object} stack  the stack part of the detail, at the slider's step
 * @param {{ who: string, what: string, bad: boolean }[]} lines
 * @param {number} count  the members the tile showed
 */
export function stackRows(stack, lines, count) {
	if (stack?.state !== "stacked" || count < 2) return "";
	const faces = lines.map((line) => `<span class="${line.bad ? "pv-fbad" : ""}">${line.who ? `<b>${esc(line.who)}:</b> ` : ""}${esc(line.what)}</span>`).join("");
	return row("Stack", `${stackHead(stack, count, { why: true })}${faces ? `<div class="pv-faces">${faces}</div>` : ""}`);
}
