// Moves as history steps (AM20 Part 5): every section and every page inside one has its own address, and so
// has an open photo. Back and Forward (the browser's, the mouse's side buttons, the phone's back gesture)
// move through them, and closing what was just opened is Back.
import { stripBasePath, withBasePath } from "../engine/base-path.mjs";

/**
 * @param {{ onPhoto: (id: string) => void, onNoPhoto: () => void, onPage: (path: string) => void }} hooks
 */
export function createHistory({ onPhoto, onNoPhoto, onPage }) {
	const photoOf = (pathname) => {
		const path = stripBasePath(pathname);
		return path.startsWith("/photo/") ? decodeURIComponent(path.slice("/photo/".length)) : null;
	};
	const here = () => stripBasePath(location.pathname) + location.search;
	/** The page under an open photo: the one it was opened from, or the Library. */
	const pageOf = (state) => (state?.page ? stripBasePath(state.page) : (photoOf(location.pathname) ? "/" : here()));

	addEventListener("popstate", () => {
		const id = history.state?.photo ?? photoOf(location.pathname);
		onPage(pageOf(history.state));
		if (id) onPhoto(id);
		else onNoPhoto();
	});

	return Object.freeze({
		/** The photo the address names when the app starts, if any. */
		initialPhoto: () => photoOf(location.pathname),
		/** The page the address names when the app starts. */
		initialPage: () => pageOf(history.state),
		/** Goes to a page as a new step; `replace` changes the current step's address instead. */
		go(path, { replace = false } = {}) {
			const internal = stripBasePath(path);
			const url = withBasePath(internal);
			if (!history.state?.photo && here() === internal) return;
			if (replace) history.replaceState({ page: internal }, "", url);
			else history.pushState({ page: internal }, "", url);
			onPage(internal);
		},
		openPhoto(id) {
			if (history.state?.photo === id) return;
			const url = withBasePath(`/photo/${encodeURIComponent(id)}`);
			// Moving to the next photo replaces the step; opening one from a page adds a step. A photo the address already
			// named is that step: Back from a second one would land on the same photo.
			if (history.state?.photo) history.replaceState({ ...history.state, photo: id }, "", url);
			else if (photoOf(location.pathname) === id) history.replaceState({ photo: id, page: pageOf(history.state) }, "", url);
			else history.pushState({ photo: id, opened: true, page: pageOf(history.state) }, "", url);
		},
		closePhoto() {
			if (!history.state?.photo) return;
			if (history.state.opened) history.back();
			else history.replaceState({ page: "/" }, "", withBasePath("/"));
		},
	});
}
