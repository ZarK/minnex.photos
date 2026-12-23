// A closer look at any photo a section or a sheet draws small: hovering it, focusing it or pressing long on
// it (or the tile that holds it) shows it large, with when and where it was taken and what its file is called. A photo that is veiled
// is not shown larger. A section needs to do nothing for this beyond drawing its thumbnails.
import { engine } from "../engine/index.mjs";
import { MONTHS, WEEKDAYS } from "./format.mjs";
import { mountHoverCard } from "./hovercard.mjs";

const THUMB = 'img[src*="/api/app/minnex-items/"]';
// A photo tile that takes the pointer itself (to be dragged or chosen) holds an image that does not: the tile is hovered.
const SELECTOR = `:is(.area, .app-modal) :is(${THUMB}, [data-photo]:has(> ${THUMB}))`;
const PHOTO = /\/api\/app\/minnex-items\/([^/?]+)\//;
const KEPT = 400;

/** What is said about a photo, by id: asked for once. */
const told = new Map();

/** The id of the photo a thumbnail shows, or null. */
export function photoIdOf(img) {
	const id = PHOTO.exec(img?.getAttribute?.("src") ?? "")?.[1];
	return id ? decodeURIComponent(id) : null;
}

/** "Thu 19 Dec 2013, 11:15", or the date alone when the time of day is not known. */
export function whenText(capturedAt, precision = "datetime") {
	if (!capturedAt) return "";
	const [date, time = ""] = capturedAt.split("T");
	const [y, m, d] = date.split("-").map(Number);
	if (!y) return "";
	if (precision === "year") return String(y);
	if (precision === "month" || !d) return `${MONTHS[m - 1]} ${y}`;
	const day = `${WEEKDAYS[new Date(Date.UTC(y, m - 1, d)).getUTCDay()].slice(0, 3)} ${d} ${MONTHS[m - 1].slice(0, 3)} ${y}`;
	return precision === "datetime" && time ? `${day}, ${time.slice(0, 5)}` : day;
}

/**
 * When and where a photo was taken and its name: { capturedAt, precision, when, place, name }.
 * @param {string} id
 */
export function aboutPhoto(id) {
	if (!told.has(id)) {
		if (told.size > KEPT) told.clear();
		told.set(id, engine.items.get(id, ["values", "place"]).then(({ minnexItem }) => {
			const listing = minnexItem.listing ?? {};
			const place = minnexItem.place?.place;
			return {
				capturedAt: listing.capturedAt ?? null,
				precision: listing.capturedAtPrecision ?? "datetime",
				when: whenText(listing.capturedAt, listing.capturedAtPrecision),
				place: place ? [place.label ?? place.local ?? place.name, place.town !== (place.label ?? place.local) ? place.town : null].filter(Boolean).join(", ") : "",
				name: listing.fileName ?? listing.displayName ?? "",
			};
		}).catch((error) => {
			told.delete(id);
			throw error;
		}));
	}
	return told.get(id);
}

/** Shows every small photo large on hover, focus and long press. Called once, by the app. */
export function mountPhotoPreview() {
	mountHoverCard(SELECTOR, async (el) => {
		const img = el.matches(THUMB) ? el : el.querySelector(`:scope > ${THUMB}`);
		const id = photoIdOf(img);
		// Only what may be shown small may be shown large, and surfaces that render full interactive tiles opt out.
		if (!id || !img.dataset.clear || el.closest("[data-no-preview]")) return null;
		let about = { when: "", place: "", name: "" };
		try {
			about = await aboutPhoto(id);
		} catch {
			// The photo still shows large without its words.
		}
		return { one: engine.items.thumbnailUrl(id, "large"), title: about.when || about.name, sub: [about.place, about.when ? about.name : ""].filter(Boolean).join(" · "), place: "below" };
	});
	engine.events.on("intent.applied", () => told.clear());
}
