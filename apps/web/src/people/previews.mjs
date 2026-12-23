// The small preview cards on a person's Photos tab: hovering a year on the life line shows that year's photos of the
// person, hovering someone they are often with shows that person's photos. One card serves every page.
import { mountHoverCard } from "../ui/hovercard.mjs";
import { photosView, yearView } from "./person-facts.mjs";

let mounted = false;
let current = null;

/**
 * Makes the elements with data-preview-year (of `personId`) and data-preview-person show a card. Asking again with
 * another page replaces what the cards read from; the listeners are made once.
 * @param {import("./people-page.mjs").Env} env
 * @param {{ id: string, name: string, kind?: string } | null} [person]  the person or pet whose page it is, for the years of
 *   their life line
 */
export function usePreviews(env, person = null) {
	current = { env, person };
	if (mounted) return;
	mounted = true;
	mountHoverCard("[data-preview-year], [data-preview-person]", async (el) => {
		const { env: now, person: owner } = current;
		const { library } = now.context.engine;
		if (el.dataset.previewYear) {
			if (!owner) return null;
			const year = el.dataset.previewYear;
			const answer = await library.picks({ view: yearView(owner.id, year, owner.kind), n: 4 });
			return { title: `${owner.name}, ${year}`, count: answer.count, thumbs: answer.tiles.map((tile) => tile.thumbnailUrl), place: "below" };
		}
		const other = now.index.get(el.dataset.previewPerson);
		if (!other) return null;
		const answer = await library.picks({ view: photosView(other.id, other.kind), n: 4 });
		return { title: other.name, count: answer.count, thumbs: answer.tiles.map((tile) => tile.thumbnailUrl), place: "below" };
	});
}
