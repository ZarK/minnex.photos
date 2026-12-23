// "Look like your selection": while faces are chosen in a review, the engine says how alike the others are, and
// the alike ones are marked in place (their tiles do not move). Asked a moment after the choice stops changing.
import { alikeFaces } from "./model.mjs";

/** How alike faces must be to the choice to be marked. */
export const ALIKE = 0.5;
const AMONG = 1_500;
const DELAY = 250;
/** How many chosen faces the likeness is worked out against; a larger choice is sampled evenly. */
export const SELECTED = 500;

/**
 * The chosen faces the likeness is worked out against: all of them, or an even sample of `most` of a larger
 * choice, which says as well what the choice looks like.
 * @param {string[]} chosen
 */
export function selectionSample(chosen, most = SELECTED) {
	if (chosen.length <= most) return chosen;
	return Array.from({ length: most }, (_, at) => chosen[Math.floor((at * chosen.length) / most)]);
}

/**
 * @param {object} options
 * @param {ReturnType<typeof import("../engine/people.mjs").createPeople>} options.people
 * @param {ReturnType<typeof import("./face-grid.mjs").createFaceGrid>} options.grid
 * @param {() => boolean} options.isClosed
 */
export function createAlike({ people, grid, isClosed }) {
	let run = 0;
	let timer = 0;

	async function find() {
		const mine = ++run;
		const among = grid.open().filter((tile) => !grid.chosen.has(tile.faceId)).slice(0, AMONG).map((tile) => tile.faceId);
		if (grid.count === 0 || among.length === 0) return;
		try {
			const answer = await people.likeness(selectionSample([...grid.chosen]), among);
			if (mine === run && !isClosed()) grid.setAlike(alikeFaces(answer.likeness, ALIKE));
		} catch {
			// Without a likeness the choice still works.
		}
	}

	return {
		/** The choice changed: forget what was marked when nothing is chosen, else look again shortly. */
		schedule() {
			clearTimeout(timer);
			if (grid.count === 0) {
				run += 1;
				if (grid.alike().length) grid.setAlike([]);
				return;
			}
			timer = setTimeout(find, DELAY);
		},
		/** The grid is drawn away: nothing asked for marks it any more. */
		stop() {
			clearTimeout(timer);
			run += 1;
		},
	};
}
