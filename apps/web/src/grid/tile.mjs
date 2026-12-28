// A tile's HTML: its colour at once, the thumbnail when its
// row settles near the view, and stickers for what the photo is. Sensitive photos stay veiled, saying so
// without saying what they show.
import { appUrl } from "../engine/base-path.mjs";
import { TILE } from "../engine/index.mjs";
import { countTip } from "../library/stack-levels.mjs";
import { clock, dayToDate, esc, MONTHS, WEEKDAYS } from "../ui/format.mjs";

const LIVE = '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" aria-hidden="true"><circle cx="8" cy="8" r="1.7"/><circle cx="8" cy="8" r="4"/><circle cx="8" cy="8" r="6.4" stroke-dasharray="0.9 1.5"/></svg>';
const HEART = '<svg viewBox="0 0 16 16" fill="currentColor" aria-hidden="true"><path d="M8 13.7 2.4 8.3a3.6 3.6 0 0 1 5.1-5.1L8 3.7l.5-.5a3.6 3.6 0 0 1 5.1 5.1z"/></svg>';

/** The tile colour of the grid index: bit 24 says the photo has one. */
export function colorOf(value) {
	return (value & 0x0100_0000) === 0 ? null : `#${(value & 0xff_ffff).toString(16).padStart(6, "0")}`;
}

/**
 * @param {object} tile
 * @param {number} tile.index      position in the result
 * @param {number} tile.x
 * @param {number} tile.w
 * @param {number} tile.h
 * @param {number} tile.flags
 * @param {number} tile.size       members in the tile (a stack)
 * @param {number} tile.copies     file copies of the cover
 * @param {string | null} tile.color
 * @param {string | null} tile.mark  a sticker for the first tile of a month or group (Grid layout)
 * @param {number} [tile.day]      the day it was taken, as the grid index counts days; −1 without a date
 * @param {number} [tile.dpr]      device pixels per CSS pixel, for the thumbnail tier
 * @param {object | null} data     the tile window's display data, when it has arrived
 * @param {boolean} chosen
 */
/** The narrowest tile that says why it shows no picture (px). */
const WAIT_FROM = 88;

/** The thumbnail tier URL for a tile, or "" when no thumbnail URL is available yet. */
export function tileImageUrl(tile, data) {
	if (!data?.thumbnailUrl) return "";
	const blurred = (tile.flags & TILE.blurred) !== 0;
	return tierUrl(data.thumbnailUrl, blurred ? 1 : Math.max(tile.w, tile.h) * (tile.dpr ?? 1));
}

/** The attributes, resolved image URL, and non-image inner markup of one tile. */
export function tileDescriptor(tile, data, chosen) {
	const { flags } = tile;
	const blurred = (flags & TILE.blurred) !== 0;
	const classes = ["tile", "vg-tile"];
	if (tile.size > 1 || tile.copies > 1) classes.push("stack");
	if ((flags & TILE.scan) !== 0 && tile.mark === undefined) classes.push("print");
	if ((flags & TILE.leftOut) !== 0) classes.push("left-out");
	if ((flags & TILE.favorite) !== 0) classes.push("fav");
	if (blurred) classes.push("sens");
	if (chosen) classes.push("sel");
	const style = `left:${tile.x}px;width:${tile.w}px;height:${tile.h}px${tile.color && !blurred ? `;--c:${tile.color}` : ""}`;
	const kind = (flags & TILE.video) !== 0 ? "Video" : "Photo";
	const label = blurred ? "Sensitive photo, blurred" : `${kind}, ${dayWords(tile.day, data)}`;
	// A sensitive photo is drawn blurred from its smallest picture.
	const imgUrl = tileImageUrl(tile, data);
	const overlaysHtml = `${tile.w >= WAIT_FROM && !imgUrl && data && !blurred ? '<span class="tile-wait">No preview yet</span>' : ""}${tile.mark ? `<span class="stk daymark">${esc(tile.mark)}</span>` : ""}${blurred ? `<span class="sens-veil"><span>Sensitive</span><span class="sens-show" data-reveal="${tile.index}">Show</span></span>` : stickers(tile, data)}${(flags & TILE.leftOut) !== 0 ? `<span class="stk leftout"${tip(STICKER_TIPS.leftOut)}>Excluded</span>` : ""}<span class="selmark" aria-hidden="true"></span>`;
	return { classes, style, label, blurred, imgUrl, overlaysHtml };
}

export function tileHtml(tile, data, chosen, { immediateSrc = false } = {}) {
	const d = tileDescriptor(tile, data, chosen);
	const src = d.imgUrl ? ` ${immediateSrc ? "src" : "data-src"}="${esc(d.imgUrl)}"` : "";
	return `<button class="${d.classes.join(" ")}" data-t="${tile.index}" style="${d.style}" aria-label="${d.label}"><img${src} decoding="async" alt="">${d.overlaysHtml}</button>`;
}

/** "Saturday 14 June 2019", a rough date's own words, or "no date". */
function dayWords(day, data) {
	if (data?.roughDate?.short) return data.roughDate.short;
	const date = day === undefined ? null : dayToDate(day);
	return date ? `${WEEKDAYS[date.getUTCDay()]} ${date.getUTCDate()} ${MONTHS[date.getUTCMonth()]} ${date.getUTCFullYear()}` : "no date";
}

/** The thumbnail address at the tier that covers `pixels` on its long side: small 256, medium 512, large 1024. */
export function tierUrl(url, pixels) {
	const tier = pixels <= 256 ? "small" : pixels <= 512 ? "medium" : "large";
	return url.replace(/([?&]size=)(small|medium|large)/, `$1${tier}`);
}

// Disconnected external drives (`not_connected`) browse cleanly from cached previews without a tile badge;
// offline status is shown calmly in Details and only when an action needs the original file.
const FILE_STATES = { original_missing: "File missing", in_the_cloud: "In the cloud" };
const FILE_STATE_TIPS = {
	original_missing: "Original file missing",
	in_the_cloud: "This photo is in the cloud, not on this computer",
};

/** A hint for the hover card, in plain words. */
const tip = (text) => ` data-tip="${esc(text)}"`;

/** What a sticker says when the pointer rests on it. */
export const STICKER_TIPS = Object.freeze({
	live: "Live Photo",
	raw: "RAW file",
	proRaw: "Apple ProRAW file",
	scan: "Scanned print",
	leftOut: "Excluded from library",
	favorite: "Favourite",
});

/** "Video, 0:16", "Slow-motion video, 0:16" or plain "Video" when its length is not known. */
export function durationTip(slowMotion, seconds) {
	const length = clock(seconds);
	return `${slowMotion ? "Slow-motion video" : "Video"}${length ? `, ${length}` : ""}`;
}

export { countTip } from "../library/stack-levels.mjs";

function stickers(tile, data) {
	const out = [];
	const faces = data?.faces;
	if (Array.isArray(faces) && faces.length > 0) {
		const shown = faces.slice(0, 3).map((face) => face.cropUrl
			? `<span class="face photo" style="background-image:url(${esc(appUrl(face.cropUrl))});background-size:cover" data-person="${esc(face.personId ?? "")}"></span>`
			: `<span class="face">${esc(initials(face.name))}</span>`).join("");
		const names = faces.map((face) => face.name).filter(Boolean);
		out.push(`<span class="faces"${names.length ? tip(`In this photo: ${names.join(", ")}`) : ""}>${shown}${faces.length > 3 ? `<span class="face more">+${faces.length - 3}</span>` : ""}</span>`);
	}
	if (data?.roughDate?.short) out.push(`<span class="stk nodate"${tip("Approximate date")}>${esc(data.roughDate.short)}</span>`);
	else if (data?.place) out.push(`<span class="stk place"${tip(`Taken at ${data.place}`)}>${esc(data.place)}</span>`);
	if ((tile.flags & TILE.favorite) !== 0) out.push(`<span class="stk fav" aria-label="Favourite"${tip(STICKER_TIPS.favorite)}>${HEART}</span>`);
	if ((tile.flags & TILE.scan) !== 0) out.push(`<span class="stk scan"${tip(STICKER_TIPS.scan)}>scan</span>`);
	if (data?.fileState && FILE_STATES[data.fileState]) out.push(`<span class="stk filestate"${tip(FILE_STATE_TIPS[data.fileState])}>${FILE_STATES[data.fileState]}</span>`);
	if ((tile.flags & TILE.motion) !== 0 && (tile.flags & TILE.video) === 0) out.push(`<span class="stk live" aria-label="Live"${tip(STICKER_TIPS.live)}>${LIVE}</span>`);
	else if ((tile.flags & (TILE.raw | TILE.proRaw)) !== 0) {
		const pro = (tile.flags & TILE.proRaw) !== 0;
		out.push(`<span class="stk raw"${tip(pro ? STICKER_TIPS.proRaw : STICKER_TIPS.raw)}>${pro ? "ProRAW" : "RAW"}</span>`);
	}
	if ((tile.flags & TILE.video) !== 0) {
		const slow = (tile.flags & TILE.slowMotion) !== 0;
		out.push(`<span class="stk dur"${tip(durationTip(slow, data?.durationSeconds))}>${slow ? "slo-mo " : ""}${clock(data?.durationSeconds)}</span>`);
	} else if (tile.size > 1) out.push(`<span class="stk count"${tip(countTip(tile.size, 1, tile.level))}>×${tile.size}</span>`);
	else if (tile.copies > 1) out.push(`<span class="stk count"${tip(countTip(1, tile.copies))}>×${tile.copies}</span>`);
	return out.join("");
}

const initials = (name) => String(name ?? "?").split(/\s+/).filter(Boolean).slice(0, 2).map((part) => part[0]).join("").toUpperCase();
