// Placing photos by hand from anywhere: photos chosen in the Library or the one shown in the photo view open in the
// sorter of Tidy, with the photos around them as the evidence. Their own days make the moment. A chosen photo
// that has a place stays there unless it is moved, and nothing is written until "Place them".
import { createTidyAny } from "../engine/tidy-any.mjs";
import { fmt } from "../ui/format.mjs";
import { DAYS_READ, MOST_PLACED, NO_DAY, daysOfPhotos, markStaying, placeSub, placeTitle, withoutStaying } from "./any-logic.mjs";
import { ensureStyles } from "./any-styles.mjs";
import { placeGroups, planModel } from "./plan-model.mjs";
import { openSorter } from "./sorter.mjs";
import { placedText } from "./where-cards.mjs";

/**
 * Opens the sorter for photos and places them where the user sorts them.
 * @param {object} context  the section context (shell/areas.mjs): `engine`, `status`, `go`, `openPhoto`
 * @param {string[]} minnexItemIds
 * @param {{ onDone?: () => void, surface?: string }} [options]
 *   onDone: called after photos were placed, and after that was taken back; surface: "library_selection_bar" or "photo_view"
 * @returns {Promise<boolean>} resolves when the sorter closes: whether photos were placed
 */
export async function placeOnMap(context, minnexItemIds, { onDone, surface = "library_selection_bar" } = {}) {
	const ids = [...new Set(minnexItemIds)];
	if (ids.length === 0) return false;
	if (ids.length > MOST_PLACED) {
		context.status(`Choose at most ${fmt(MOST_PLACED)} photos to place at a time.`);
		return false;
	}
	const api = createTidyAny(context.engine.client);
	const [plan] = await Promise.all([api.placePlan(ids).catch((error) => error), ensureStyles("/tidy/tidy.css")]);
	if (plan instanceof Error) {
		context.status(plan?.status === 404 ? "These photos are not in the library any more." : "The places around these photos could not be read. Try again.");
		return false;
	}
	const model = markStaying(planModel(plan));
	// Every place of the plan has its name before the sorter opens.
	await Promise.all([...model.places, ...model.around].map(async (place) => {
		place.named = await api.tidy.placeName(place.position[0], place.position[1]);
	}));

	const app = { context, tidy: api.tidy, engine: context.engine, go: context.go, said: context.status };
	const card = { data: { momentKey: plan.momentKey, day: plan.day, hours: plan.hours, minnexItemIds: ids }, reliable: plan.clockReliable };
	let placed = false;
	return new Promise((resolve) => {
		const sheet = openSorter(app, {
			card,
			model,
			onPlace: async (sorted) => {
				const written = withoutStaying(sorted);
				const groups = placeGroups(written);
				if (groups.length === 0) return;
				const answered = await api.setPlaces(groups, surface);
				placed = true;
				context.status(`${placedText(written)}.`, async () => {
					await api.undo(answered);
					onDone?.();
				});
				onDone?.();
			},
			onClose: () => resolve(placed),
		});
		// The sheet names the photos and the days they are from, not one moment.
		sheet.el.querySelector(".td-scap")?.remove();
		sheet.setTitle(placeTitle(ids.length), placeSub({ days: plan.day === NO_DAY ? [] : [plan.day], undated: 0 }));
		api.dates(ids, { limit: DAYS_READ }).then((dates) => {
			if (sheet.el.isConnected) sheet.setTitle(placeTitle(ids.length), placeSub(daysOfPhotos(dates)));
		}).catch(() => {});
	});
}
