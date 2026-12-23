// The magnifier of a face tile: shows the face in its photo, moving through the faces the grid still has open.
import { openFaceView } from "./face-view.mjs";

/**
 * @param {object} options
 * @param {import("./people-page.mjs").Env} options.env
 * @param {ReturnType<typeof import("./face-grid.mjs").createFaceGrid>} options.grid
 * @param {string} options.faceId
 * @param {string} [options.forPerson]  a person whose own faces may show even when they are hidden
 * @param {(faceId: string, personId: string) => Promise<void> | void} [options.onReassign]  one-click reassignment from the viewer
 */
export function lookAt({ env, grid, faceId, forPerson, onReassign = null }) {
	const tile = grid.tile(faceId);
	if (!tile?.minnexItemId) return;
	const open = grid.open().map((entry) => entry.faceId);
	openFaceView({
		env,
		faceId,
		minnexItemId: tile.minnexItemId,
		ids: open,
		itemOf: (id) => grid.tile(id)?.minnexItemId,
		looksLikeOf: (id) => grid.tile(id)?.looksLike ?? null,
		select: { has: (id) => grid.chosen.has(id), toggle: (id) => grid.set([id], !grid.chosen.has(id)) },
		onReassign,
		forPerson,
	});
}
