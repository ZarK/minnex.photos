// The files a photo was found in: the Files row of the details, and the columns of the compare view with the values the
// photo uses and where the files differ. Pure: strings and numbers from the file copies of the detail.
import { esc } from "../ui/format.mjs";
import { cameraText, coordinatesText, distanceText, joinDot, link, note, pixelsText, plural, row, sizeText, whenText } from "./words.mjs";

const KIND = { camera: "from the camera", social: "saved from an app", screenshot: "screenshot" };
const KIND_LONG = { camera: "Straight from the camera", social: "Saved from an app", screenshot: "A screenshot", scan: "A scan", none: "No camera data" };
const ROLE = { motion_clip: "Live Photo clip", raw_source: "RAW" };

/** The state of a file copy that is not present and local, as one tag, in the order of the spec; "" when it is fine. */
export function stateTag(copy, notConnected = false) {
	if (notConnected) return "Not connected";
	if (copy.state === "missing") return "Missing";
	if (copy.state === "replaced") return "Replaced";
	if (copy.damaged) return "Damaged";
	if (copy.availability === "cloud_only") return "In the cloud";
	return "";
}

/**
 * The tags of a file line: Shown, Set aside, Edited version (stated by explicit metadata or marked by the user), the kind,
 * the capture role and the state. Each is `{ text, strong }`.
 */
export function fileTags(copy, { shown, notConnected }) {
	const tags = [];
	if (shown) tags.push({ text: "Shown", strong: true });
	if (copy.setAside) tags.push({ text: "Set aside" });
	if (copy.isEditedVersion) tags.push({ text: "Edited version" });
	if (KIND[copy.origin]) tags.push({ text: KIND[copy.origin] });
	if (ROLE[copy.captureRole]) tags.push({ text: ROLE[copy.captureRole] });
	const state = stateTag(copy, notConnected);
	if (state) tags.push({ text: state });
	return tags;
}

const tagsHtml = (tags) => tags.map((tag) => (tag.strong ? `<b>${esc(tag.text)}</b>` : esc(tag.text))).join(" · ");

/**
 * The split-off file copies of a minnex item that its file copies know of: the user said they are not this photo.
 * @returns {string[]} their ids
 */
export function splitOffIds(detail) {
	const own = new Set((detail?.fileCopies ?? []).map((copy) => copy.fileCopyId));
	const ids = new Set();
	for (const copy of detail?.fileCopies ?? []) {
		for (const decision of copy.pairDecisions ?? []) {
			if (decision.by === "user" && decision.signal === "user_split" && !own.has(decision.otherFileCopyId)) ids.add(decision.otherFileCopyId);
		}
	}
	return [...ids];
}

/** One line of the Files row: a thumbnail, the name, where it is, how big, and its tags. `blurred` keeps the thumbnail veiled. */
export function fileLine(copy, { thumbUrl, blurred, notConnected }) {
	const where = joinDot([esc(copy.sourceFolderName ?? ""), esc(copy.folder ?? ""), pixelsText(copy.width, copy.height).replace(/ × /, "×"), sizeText(copy.fileSize)]);
	const tags = tagsHtml(fileTags(copy, { shown: copy.isShown, notConnected }));
	return `<div class="pv-fl${copy.isShown ? " shown" : ""}"><span class="pv-fthumb${blurred ? " veiled" : ""}" data-fthumb="${esc(copy.fileCopyId)}" tabindex="0" role="img" aria-label="${esc(copy.fileName)}"><img src="${esc(thumbUrl)}" alt="" loading="lazy" decoding="async"></span>`
		+ `<span class="pv-fn"><b>${esc(copy.fileName)}</b><span>${where}</span>${tags ? `<span class="pv-ftags">${tags}</span>` : ""}</span></div>`;
}

/**
 * The File or Files row.
 * @param {object} detail
 * @param {{ thumbUrl: (id: string) => string, blurred: boolean, notConnected: boolean }} ctx
 */
export function filesRows(detail, ctx) {
	const copies = detail?.fileCopies ?? [];
	if (!copies.length) return "";
	const lines = copies.map((copy) => fileLine(copy, { thumbUrl: ctx.thumbUrl(copy.fileCopyId), blurred: ctx.blurred, notConnected: ctx.notConnected && copy.isShown })).join("");
	const split = splitOffIds(detail).length;
	if (copies.length < 2) {
		const aside = split ? note(`${plural(split, "file")} you said ${split === 1 ? "is" : "are"} not this photo ${link("compare", "Compare")}`) : "";
		return row("File", `${lines}${aside}`);
	}
	const why = detail.values?.sources?.canonical?.chosenBy === "user" ? "You chose the file that shows it." : "Shown from the file with the highest quality score.";
	// The detail lists the first files only; the compare view has all of them.
	const total = Math.max(copies.length, detail.values?.counts?.files ?? 0);
	const more = total > copies.length ? note(`and ${total - copies.length} more ${link("compare", "Compare")}`) : "";
	return row("Files", `<div class="pv-flist">${lines}</div>${more}${note(`This photo is in ${total} files. ${why}`)}<div class="pv-acts"><button type="button" class="btn" data-act="compare">Compare files</button></div>`);
}

// ---------- the compare view ----------
/** How a file copy's own time came to be, in words. */
const timeHow = (time) => (time.standIn || time.precision !== "datetime" ? "only the date" : {
	camera: "from the camera",
	sidecar: time.sourceKey?.startsWith("osxphotos:") ? "from Apple Photos" : time.sourceKey?.startsWith("takeout:") ? "from Google Takeout" : "from a sidecar file",
	file_name: "from the file name",
	folder: "from the folder name",
	file_date: "from the file’s date",
}[time.source] ?? "from the camera");

const cellTime = (copy) => (copy.capturedAt?.local ? whenText(copy.capturedAt.local, !(copy.capturedAt.standIn || copy.capturedAt.precision !== "datetime")) : "");
const cellCamera = (copy) => (copy.camera ? cameraText(copy.camera.make, copy.camera.model) : "");
const kindText = (copy) => KIND_LONG[copy.origin] ?? "No camera data";
const sharpText = (percentile) => (percentile >= 40 ? "sharp" : percentile >= 15 ? "a little soft" : "blurry");

/**
 * The compare view's columns as data: the minnex item's file copies, then the ones split off; each with its cells. A cell that has
 * a value the photo uses is `used`; one whose text differs from the used one is `differs` and can be used.
 * @param {object} view  the answer of the file copies route
 * @param {(position: { latitude: number, longitude: number }) => string | undefined} placeName  the place name at a position, when known
 */
export function compareColumns(view, placeName = () => undefined) {
	const copies = view?.fileCopies ?? [];
	const byId = new Map([...copies, ...(view?.splitOff ?? [])].map((copy) => [copy.fileCopyId, copy]));
	const used = view?.used ?? {};
	const usedCopy = (field) => byId.get(used[field]);
	const placeOf = (copy) => (copy.gps ? placeName(copy.gps) ?? coordinatesText(copy.gps.latitude, copy.gps.longitude) : "");
	const text = { capturedAt: cellTime, location: placeOf, camera: cellCamera };
	const make = (copy, apart) => {
		const own = { capturedAt: cellTime(copy), location: placeOf(copy), camera: cellCamera(copy) };
		const cell = (field) => {
			const isUsed = used[field] === copy.fileCopyId;
			const reference = usedCopy(field);
			const differs = !!own[field] && !isUsed && !!reference && own[field] !== text[field](reference);
			return { value: own[field], isUsed, differs, canUse: differs && !apart };
		};
		const gps = copy.gps;
		const reference = usedCopy("location")?.gps;
		let gpsSub = "";
		if (gps && used.location === copy.fileCopyId) gpsSub = "the position the photo uses";
		else if (gps && reference) {
			const metres = gps.distanceMeters ?? 0;
			gpsSub = metres < 5 ? "the same spot as the one used" : `${distanceText(metres)} from the one used`;
		}
		return {
			id: copy.fileCopyId,
			copy,
			apart,
			name: copy.fileName,
			folder: joinDot([copy.sourceFolderName ?? "", copy.folder ?? ""]),
			pixels: pixelsText(copy.width, copy.height),
			megapixels: copy.megapixels ? `${copy.megapixels} MP` : "",
			size: sizeText(copy.fileSize),
			format: String(copy.format ?? "").toUpperCase(),
			kind: kindText(copy),
			taken: cell("capturedAt"),
			takenHow: copy.capturedAt?.local ? timeHow(copy.capturedAt) : "",
			place: cell("location"),
			gps: gps ? coordinatesText(gps.latitude, gps.longitude, 5) : "",
			gpsSub,
			camera: cell("camera"),
			sharp: copy.sharpnessPercentile != null ? sharpText(copy.sharpnessPercentile) : "",
			sharpSub: copy.sharpnessPercentile != null ? `sharper than ${copy.sharpnessPercentile}% of the library` : "",
			tags: [
				view.shownFileCopyId === copy.fileCopyId ? { text: "Shown", cls: "shown" } : null,
				copy.setAside ? { text: "Set aside" } : null,
				copy.isEditedVersion ? { text: "Edited version" } : null,
				apart ? { text: "Not this photo" } : null,
				ROLE[copy.captureRole] ? { text: ROLE[copy.captureRole] } : null,
				stateTag(copy) ? { text: stateTag(copy) } : null,
			].filter(Boolean),
			edit: apart ? null : {
				marked: copy.markedEdit === true,
				text: copy.markedEdit ? "Unmark as edit" : "Mark as an edit",
				testId: copy.markedEdit ? `file-copy-${copy.fileCopyId}-unmark-edit` : `file-copy-${copy.fileCopyId}-mark-edit`,
			},
			canShow: !apart && !copy.isCanonical && copy.canShow !== false && !copy.setAside && copy.captureRole !== "motion_clip",
		};
	};
	return [...copies.map((copy) => make(copy, false)), ...(view?.splitOff ?? []).map((copy) => make(copy, true))];
}

/** The line under the compare view's title. */
export const compareSubtitle = (whenLine) => `${whenLine} · the photo takes each value from the file marked “used”`;

/** "4 files of this photo". */
export const compareTitle = (count) => `${plural(count, "file")} of this photo`;
